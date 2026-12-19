using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using System.Globalization;
using System.Text.Json;
using StackExchange.Redis;

public class KycService : IKycService
{
    private readonly KycDbContext _db;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<KycService> _logger;
    private readonly IUserVerificationProvider _userVerificationProvider;
    private readonly IRekognitionProvider _rekognitionProvider;
    private readonly IConnectionMultiplexer _redis;

    public KycService(
        KycDbContext db,
        IServiceScopeFactory scopeFactory,
        ILogger<KycService> logger,
        IUserVerificationProvider userVerificationProvider,
        IRekognitionProvider rekognitionProvider,
        IConnectionMultiplexer redis)
    {
        _db = db;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _userVerificationProvider = userVerificationProvider;
        _rekognitionProvider = rekognitionProvider;
        _redis = redis;
    }

    public Task<IdentitySearchOutcome> SearchUserNin(Guid userId, string identityNumber) =>
        SearchUserIdentity(userId, identityNumber, "nin");

    public Task<IdentitySearchOutcome> SearchUserBvn(Guid userId, string identityNumber) =>
        SearchUserIdentity(userId, identityNumber, "bvn");

    public async Task<KycVerificationResult?> VerifyPhoto(
        Guid userId,
        Guid searchId,
        byte[] photo)
    {
        var cached = await TakeIdentitySearch(userId, searchId);
        if (cached is null)
        {
            return null;
        }

        var hasSingleFace = HasSupportedImageSignature(photo)
            && await _rekognitionProvider.HasSingleFace(photo);
        var matched = hasSingleFace
            && await _rekognitionProvider.FacesMatch(cached.Photo, photo);
        var status = matched ? VerificationStatus.Verified : VerificationStatus.Failed;

        var verification = await _db.KycVerifications
            .FirstOrDefaultAsync(record => record.id == searchId
                && record.entityId == userId
                && record.entityType == "user"
                && record.status == VerificationStatus.InProgress);

        if (verification is null)
        {
            return null;
        }

        verification.status = status;
        verification.failureReason = matched
            ? null
            : "The captured photo did not match the identity record.";
        verification.completedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        if (matched)
        {
            using var scope = _scopeFactory.CreateScope();
            var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
            await userService.SetVerified(
                userId,
                cached.DateOfBirth.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                verification.identityType,
                verification.identityNumber,
                $"{cached.FirstName.Trim()} {cached.LastName.Trim()}");
        }

        return new KycVerificationResult
        {
            status = status,
            message = matched
                ? "The identity record and captured face were successfully verified."
                : "The captured photo did not match the identity record or did not contain exactly one face."
        };
    }

    private async Task<IdentitySearchOutcome> SearchUserIdentity(
        Guid userId,
        string identityNumber,
        string identityType)
    {
        var search = identityType == "nin"
            ? await _userVerificationProvider.SearchNin(identityNumber)
            : await _userVerificationProvider.SearchBvn(identityNumber);
        if (search.Profile is null)
        {
            return new IdentitySearchOutcome(null, search.Message);
        }

        var profile = search.Profile;
        var verification = await _db.KycVerifications
            .FirstOrDefaultAsync(record => record.entityId == userId
                && record.entityType == "user"
                && record.status == VerificationStatus.InProgress);
        var searchId = verification?.id ?? Guid.NewGuid();
        var now = DateTime.UtcNow;

        if (verification is null)
        {
            verification = new KycVerification
            {
                id = searchId,
                entityId = userId,
                entityType = "user",
                identityType = identityType,
                identityNumber = identityNumber,
                status = VerificationStatus.InProgress,
                createdAt = now
            };
            _db.KycVerifications.Add(verification);
        }
        else
        {
            verification.identityType = identityType;
            verification.identityNumber = identityNumber;
            verification.failureReason = null;
            verification.createdAt = now;
            verification.completedAt = null;
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException exception) when (
            exception.GetBaseException() is PostgresException postgresException
            && postgresException.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            _db.Entry(verification).State = EntityState.Detached;
            _logger.LogInformation(
                "Identity search for user {UserId} lost a race because verification is already in progress.",
                userId);
            return new IdentitySearchOutcome(null, "A verification is already in progress. Please try again shortly.");
        }

        var cachedSearch = new CachedIdentitySearch(
            userId,
            profile.FirstName,
            profile.LastName,
            profile.DateOfBirth,
            profile.Photo);
        var cacheKey = $"kyc:identity-search:{searchId:N}";
        try
        {
            var stored = await _redis.GetDatabase().StringSetAsync(
                cacheKey,
                JsonSerializer.Serialize(cachedSearch),
                TimeSpan.FromMinutes(10));

            if (stored)
            {
                _logger.LogInformation(
                    "Stored identity search {SearchId} in Redis for user {UserId} with a 10-minute TTL.",
                    searchId,
                    userId);
            }
            else
            {
                _logger.LogWarning(
                    "Redis did not store identity search {SearchId} for user {UserId}.",
                    searchId,
                    userId);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to store identity search {SearchId} in Redis for user {UserId}.",
                searchId,
                userId);
            throw;
        }

        return new IdentitySearchOutcome(
            new IdentitySearchResult(
                searchId,
                identityType,
                profile.FirstName,
                profile.LastName,
                profile.DateOfBirth),
            null);
    }

    private async Task<CachedIdentitySearch?> TakeIdentitySearch(Guid userId, Guid searchId)
    {
        const string takeIdentitySearchScript = """
            local value = redis.call('GET', KEYS[1])
            if not value then
                return nil
            end
            local cached = cjson.decode(value)
            if cached.UserId ~= ARGV[1] then
                return nil
            end
            redis.call('DEL', KEYS[1])
            return value
            """;

        try
        {
            var result = await _redis.GetDatabase().ScriptEvaluateAsync(
                takeIdentitySearchScript,
                new RedisKey[] { $"kyc:identity-search:{searchId:N}" },
                new RedisValue[] { userId.ToString() });

            if (result.IsNull)
            {
                _logger.LogDebug(
                    "Redis identity search cache miss for search {SearchId} and user {UserId}; it may be expired, consumed, or owned by another user.",
                    searchId,
                    userId);
                return null;
            }

            var cached = JsonSerializer.Deserialize<CachedIdentitySearch>((string)result!);
            if (cached is null)
            {
                _logger.LogWarning(
                    "Redis returned an empty identity search payload for search {SearchId} and user {UserId}.",
                    searchId,
                    userId);
                return null;
            }

            _logger.LogInformation(
                "Retrieved and consumed identity search {SearchId} from Redis for user {UserId}.",
                searchId,
                userId);
            return cached;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to retrieve identity search {SearchId} from Redis for user {UserId}.",
                searchId,
                userId);
            throw;
        }
    }

    private static bool HasSupportedImageSignature(byte[] bytes) =>
        (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
        || (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47
            && bytes[4] == 0x0d && bytes[5] == 0x0a && bytes[6] == 0x1a && bytes[7] == 0x0a);

    private sealed record CachedIdentitySearch(
        Guid UserId,
        string FirstName,
        string LastName,
        DateOnly DateOfBirth,
        byte[] Photo);

    public async Task<KycVerificationResult> VerifyBusinessCac(
        Guid businessId, string cacNumber)
    {
        return await StartVerification(businessId, "business", "cac", cacNumber);
    }

    private async Task<KycVerificationResult> StartVerification(
        Guid entityId,
        string entityType,
        string identityType,
        string identityNumber)
    {
        // 1. If the entity is already verified, do not create or run another attempt.
        using (var scope = _scopeFactory.CreateScope())
        {
            bool alreadyVerified = (await scope.ServiceProvider
                .GetRequiredService<IBusinessService>().GetBusiness(entityId))?.verified == true;

            if (alreadyVerified)
            {
                _logger.LogInformation(
                    "KYC verification skipped because {EntityType} {EntityId} is already verified.",
                    entityType,
                    entityId);
                return new KycVerificationResult
                {
                    status = VerificationStatus.Verified,
                    message = "Entity is already verified."
                };
            }
        }

        // 2. Idempotency: if a verification is already in flight for this entity,
        //    don't restart verification, just confirm it's running.
        var inFlight = await _db.KycVerifications
            .AnyAsync(k => k.entityId == entityId && k.status == VerificationStatus.InProgress);

        if (inFlight)
        {
            _logger.LogInformation(
                "KYC verification already in progress for {EntityType} {EntityId}.",
                entityType,
                entityId);
            return new KycVerificationResult
            {
                status = VerificationStatus.InProgress,
                message = "Verification already in progress."
            };
        }

        // 3. Persist the attempt as InProgress if verification not already in Progress,
        //  so a poll right after the kyc initiation has something to read.
        var verification = new KycVerification
        {
            entityId = entityId,
            entityType = entityType,
            identityType = identityType,
            identityNumber = identityNumber,
            status = VerificationStatus.InProgress,
            createdAt = DateTime.UtcNow
        };

        _db.KycVerifications.Add(verification);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Lost a race with a concurrent request: the filtered unique index
            // rejected the insert because another InProgress row now exists.
            // Safe to treat as "already in progress".
            _logger.LogInformation(
                "KYC verification request for {EntityType} {EntityId} lost a concurrency race; another verification is in progress.",
                entityType,
                entityId);
            return new KycVerificationResult
            {
                status = VerificationStatus.InProgress,
                message = "Verification already in progress."
            };
        }

        _logger.LogInformation(
            "KYC verification {VerificationId} started for {EntityType} {EntityId} using {IdentityType}.",
            verification.id,
            entityType,
            entityId,
            identityType);

        // 4. Kick off the provider call WITHOUT awaiting it. The controller
        //    returns 202 immediately; the work continues after the response is
        //    sent. A fresh scope is required because the request scope (and its
        //    DbContexts) is disposed when the response completes.
        _ = Task.Run(() => RunVerification(
            verification.id, entityId, entityType, identityType, identityNumber));

        return new KycVerificationResult
        {
            status = VerificationStatus.InProgress,
            message = "Verification in progress."
        };
    }

    // Returns the most recent verification attempt for the entity, or null if
    // the entity has never started one (the implicit "NotStarted" state).
    public async Task<KycVerification?> GetStatus(Guid entityId, string entityType)
    {
        return await _db.KycVerifications
            .Where(k => k.entityId == entityId && k.entityType == entityType)
            .OrderByDescending(k => k.createdAt)
            .FirstOrDefaultAsync();
    }

    // Runs after the response is sent. Resolves its own scoped services from a
    // fresh scope.
    private async Task RunVerification(
        Guid verificationId,
        Guid entityId,
        string entityType,
        string identityType,
        string identityNumber)
    {
        // Scope creation is inside the try so that even a DI failure is
        // recorded as Error instead of leaving the attempt InProgress forever.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var kycDb = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var businessService = scope.ServiceProvider.GetRequiredService<IBusinessService>();

            EntityVerificationResult result;
            if (identityType == "cac")
            {
                var businessProvider = scope.ServiceProvider
                    .GetRequiredService<IBusinessVerificationProvider>();
                result = await businessProvider.VerifyCac(identityNumber);
            }
            else
            {
                result = new EntityVerificationResult
                {
                    status = VerificationStatus.Failed,
                    message = $"Business identity type '{identityType}' is not supported."
                };
            }

            // 5. Record the outcome on the attempt.
            var verification = await kycDb.KycVerifications.FindAsync(verificationId);
            if (verification is null)
            {
                _logger.LogWarning(
                    "KYC verification {VerificationId} could not be found while recording its result.",
                    verificationId);
                return;
            }

            verification.status = result.status;
            if (result.status != VerificationStatus.InProgress)
            {
                verification.completedAt = DateTime.UtcNow;
            }
            if (result.status == VerificationStatus.Failed)
            {
                verification.failureReason = result.message;
            }
            await kycDb.SaveChangesAsync();

            _logger.LogInformation(
                "KYC verification {VerificationId} for {EntityType} {EntityId} completed with status {Status}.",
                verificationId,
                entityType,
                entityId,
                result.status);

            // 6. Update the business verification flag after recording the outcome.
            if (result.status == VerificationStatus.Verified)
            {
                await businessService.SetVerified(entityId, true);
            }
            else if (result.status == VerificationStatus.Failed)
            {
                await businessService.SetVerified(entityId, false);
            }
            // Error: no verdict was reached, so the entity's flag is left alone.
        }
        catch (Exception ex)
        {
            // A technical failure (provider down, timeout, DI, our own bug) is
            // NOT a verdict. The entity's verified flag must not change.
            // Mark the attempt Error so the client can simply retry.
            _logger.LogError(
                ex,
                "KYC verification {VerificationId} for {EntityType} {EntityId} failed with a technical error.",
                verificationId,
                entityType,
                entityId);

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var kycDb = scope.ServiceProvider.GetRequiredService<KycDbContext>();

                var verification = await kycDb.KycVerifications.FindAsync(verificationId);
                if (verification is not null && verification.status == VerificationStatus.InProgress)
                {
                    verification.status = VerificationStatus.Error;
                    verification.failureReason = ex.Message;
                    verification.completedAt = DateTime.UtcNow;
                    await kycDb.SaveChangesAsync();
                }
            }
            catch (Exception innerEx)
            {
                // Last resort: the DB is also unavailable. Nothing more we can do.
                _logger.LogError(
                    innerEx,
                    "Could not record the technical error for KYC verification {VerificationId}.",
                    verificationId);
            }
        }
    }
}

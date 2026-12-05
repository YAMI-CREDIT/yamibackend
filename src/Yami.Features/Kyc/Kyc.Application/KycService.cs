using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Globalization;

public class KycService : IKycService
{
    private readonly KycDbContext _db;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<KycService> _logger;

    public KycService(
        KycDbContext db,
        IServiceScopeFactory scopeFactory,
        ILogger<KycService> logger)
    {
        _db = db;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<KycVerificationResult> VerifyBusinessCac(
        Guid businessId, string cacNumber)
    {
        return await StartVerification(businessId, "business", "cac", cacNumber, null);
    }

    public async Task<KycVerificationResult> VerifyUserNin(
        Guid userId, string identityNumber, string name, DateOnly dateOfBirth, byte[] photo)
    {
        var submission = new IdentityVerificationSubmission(
            identityNumber, name, dateOfBirth, photo);
        return await StartVerification(userId, "user", "nin", identityNumber, submission);
    }

    public async Task<KycVerificationResult> VerifyUserBvn(
        Guid userId, string identityNumber, string name, DateOnly dateOfBirth, byte[] photo)
    {
        var submission = new IdentityVerificationSubmission(
            identityNumber, name, dateOfBirth, photo);
        return await StartVerification(userId, "user", "bvn", identityNumber, submission);
    }

    private async Task<KycVerificationResult> StartVerification(
        Guid entityId,
        string entityType,
        string identityType,
        string identityNumber,
        IdentityVerificationSubmission? identitySubmission)
    {
        // 1. If the entity is already verified, do not create or run another attempt.
        using (var scope = _scopeFactory.CreateScope())
        {
            bool alreadyVerified = entityType switch
            {
                "user" => (await scope.ServiceProvider
                    .GetRequiredService<IUserService>().GetUser(entityId))?.verified == true,
                "business" => (await scope.ServiceProvider
                    .GetRequiredService<IBusinessService>().GetBusiness(entityId))?.verified == true,
                _ => false
            };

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
            verification.id, entityId, entityType, identityType, identityNumber, identitySubmission));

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
        string identityNumber,
        IdentityVerificationSubmission? identitySubmission)
    {
        // Scope creation is inside the try so that even a DI failure is
        // recorded as Error instead of leaving the attempt InProgress forever.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var kycDb = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
            var businessService = scope.ServiceProvider.GetRequiredService<IBusinessService>();

            EntityVerificationResult result;
            if (entityType == "user")
            {
                if (identitySubmission is null)
                {
                    result = new EntityVerificationResult
                    {
                        status = VerificationStatus.Failed,
                        message = $"A user identity submission is required for {identityType} verification."
                    };
                }
                else
                {
                    var userProvider = scope.ServiceProvider
                        .GetRequiredService<IUserVerificationProvider>();
                    if (identityType == "bvn")
                    {
                        result = await userProvider.VerifyBvn(identitySubmission);
                    }
                    else if (identityType == "nin")
                    {
                        result = await userProvider.VerifyNin(identitySubmission);
                    }
                    else
                    {
                        result = new EntityVerificationResult
                        {
                            status = VerificationStatus.Failed,
                            message = $"User identity type '{identityType}' is not supported."
                        };
                    }
                }
            }
            else if (entityType == "business")
            {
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
            }
            else
            {
                result = new EntityVerificationResult
                {
                    status = VerificationStatus.Failed,
                    message = $"Entity type '{entityType}' is not supported."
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

            // 6. Flip the final outcome on the entity. Each module owns its own
            //    row: users write the Users flag, businesses the Businesses flag.
            if (result.status == VerificationStatus.Verified)
            {
                if (entityType == "user")
                {
                    var dateOfBirth = identitySubmission?.DateOfBirth
                        .ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
                    await userService.SetVerified(entityId, true, dateOfBirth);
                }
                else
                {
                    await businessService.SetVerified(entityId, true);
                }
            }
            else if (result.status == VerificationStatus.Failed)
            {
                if (entityType == "user")
                {
                    await userService.SetVerified(entityId, false);
                }
                else
                {
                    await businessService.SetVerified(entityId, false);
                }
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

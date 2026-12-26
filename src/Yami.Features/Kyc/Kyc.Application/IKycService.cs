// The Kyc module's public contract. The controller depends on this, never on
// the provider or the DbContext directly.
public interface IKycService
{
    Task<IdentitySearchOutcome> SearchUserNin(Guid userId, string identityNumber);
    Task<IdentitySearchOutcome> SearchUserBvn(Guid userId, string identityNumber);
    Task<KycVerificationResult?> VerifyPhoto(Guid userId, Guid searchId, byte[] photo);
    Task<KycVerificationResult> VerifyBusinessCac(
        Guid businessId, string cacNumber);
    Task<KycVerification?> GetStatus(Guid entityId, string entityType);
}

// The outcome of a verification attempt, ready for the controller to map to a
// status code.
public class KycVerificationResult
{
    public VerificationStatus status { get; set; }
    public string? message { get; set; }
}

public sealed record IdentitySearchResult(
    Guid SearchId,
    string IdentityType,
    string FirstName,
    string LastName,
    DateOnly DateOfBirth);

public sealed record IdentitySearchOutcome(
    IdentitySearchResult? Result,
    string? Message);

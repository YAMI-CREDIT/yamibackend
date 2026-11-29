// The Kyc module's public contract. The controller depends on this, never on
// the provider or the DbContext directly.
public interface IKycService
{
    Task<KycVerificationResult> VerifyBusinessCac(
        Guid businessId, string cacNumber);
    Task<KycVerificationResult> VerifyUserNin(
        Guid userId, string identityNumber, string name, DateOnly dateOfBirth, byte[] photo);
    Task<KycVerificationResult> VerifyUserBvn(
        Guid userId, string identityNumber, string name, DateOnly dateOfBirth, byte[] photo);
    Task<KycVerification?> GetStatus(Guid entityId, string entityType);
}

// The outcome of a verification attempt, ready for the controller to map to a
// status code.
public class KycVerificationResult
{
    public VerificationStatus status { get; set; }
    public string? message { get; set; }
}

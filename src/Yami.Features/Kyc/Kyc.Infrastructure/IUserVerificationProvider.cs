public interface IUserVerificationProvider
{
    Task<EntityVerificationResult> VerifyNin(IdentityVerificationSubmission submission);
    Task<EntityVerificationResult> VerifyBvn(IdentityVerificationSubmission submission);
}

public sealed record IdentityVerificationSubmission(
    string IdentityNumber,
    string Name,
    DateOnly DateOfBirth,
    byte[] Photo);

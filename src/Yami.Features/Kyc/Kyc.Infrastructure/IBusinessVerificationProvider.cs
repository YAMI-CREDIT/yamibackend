public interface IBusinessVerificationProvider
{
    Task<EntityVerificationResult> VerifyCac(string cacNumber);
}
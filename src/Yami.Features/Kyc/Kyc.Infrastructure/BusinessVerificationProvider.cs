using Microsoft.Extensions.Logging;

public sealed class BusinessVerificationProvider : IBusinessVerificationProvider
{
    private readonly ILogger<BusinessVerificationProvider> _logger;

    public BusinessVerificationProvider(ILogger<BusinessVerificationProvider> logger)
    {
        _logger = logger;
    }

    public Task<EntityVerificationResult> VerifyCac(string cacNumber)
    {
        _logger.LogWarning("CAC business verification was requested, but the provider is not configured.");
        return Task.FromResult(new EntityVerificationResult
        {
            status = VerificationStatus.Failed,
            message = "CAC verification is not configured."
        });
    }
}
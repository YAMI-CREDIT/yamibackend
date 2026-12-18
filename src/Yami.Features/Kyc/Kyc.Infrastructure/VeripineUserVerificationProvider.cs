using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class KycOptions
{
    public string VeripineApiKey { get; set; } = string.Empty;
    public string VeripineNinEndpoint { get; set; } = "https://veripine.com/api/nin-verification";
    public string VeripineBvnEndpoint { get; set; } = "https://veripine.com/api/bvn-verification";
}

public class VeripineUserVerificationProvider : IUserVerificationProvider
{
    private readonly HttpClient _httpClient;
    private readonly KycOptions _options;
    private readonly ILogger<VeripineUserVerificationProvider> _logger;

    public VeripineUserVerificationProvider(
        HttpClient httpClient,
        IOptions<KycOptions> options,
        ILogger<VeripineUserVerificationProvider> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public Task<IdentityProfileSearchResult> SearchNin(string identityNumber) =>
        SearchIdentity(identityNumber, isBvn: false);

    public Task<IdentityProfileSearchResult> SearchBvn(string identityNumber) =>
        SearchIdentity(identityNumber, isBvn: true);

    private async Task<IdentityProfileSearchResult> SearchIdentity(string identityNumber, bool isBvn)
    {
        if (string.IsNullOrWhiteSpace(_options.VeripineApiKey))
        {
            throw new InvalidOperationException("Kyc:VeripineApiKey is not configured.");
        }

        var identityType = isBvn ? "BVN" : "NIN";
        object searchRequest = isBvn
            ? new { bvn = identityNumber, consent = true }
            : new { nin = identityNumber, consent = true };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            isBvn ? _options.VeripineBvnEndpoint : _options.VeripineNinEndpoint)
        {
            Content = JsonContent.Create(searchRequest)
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _options.VeripineApiKey);

        using var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Veripine {IdentityType} search returned HTTP status {StatusCode}.",
                identityType,
                response.StatusCode);
        }
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(responseStream);
        
        var root = document.RootElement;
        if (!TryGetPropertyValue(root, "status", out var status)
            || !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            var message = GetPropertyValue(root, "message");
            return new IdentityProfileSearchResult(null, string.IsNullOrWhiteSpace(message)
                ? $"The {identityType} record could not be found or verified by the provider."
                : message);
        }

        if (!root.TryGetProperty("data", out var responseData)
            || !responseData.TryGetProperty("data", out var profile)
            || profile.ValueKind != JsonValueKind.Object)
        {
            return new IdentityProfileSearchResult(null, $"The provider returned an unrecognized {identityType} response.");
        }

        var firstName = GetPropertyValue(profile, isBvn ? "firstName" : "firstname");
        var lastName = GetPropertyValue(profile, isBvn ? "lastName" : "surname");
        var dateOfBirthValue = GetPropertyValue(profile, isBvn ? "dateOfBirth" : "birthdate");
        var photoValue = GetPropertyValue(profile, isBvn ? "base64Image" : "photo");
        if (string.IsNullOrWhiteSpace(firstName)
            || string.IsNullOrWhiteSpace(lastName)
            || string.IsNullOrWhiteSpace(dateOfBirthValue)
            || string.IsNullOrWhiteSpace(photoValue))
        {
            return new IdentityProfileSearchResult(null, $"The {identityType} record is missing required profile or photo data.");
        }

        if (!DateOnly.TryParseExact(
                dateOfBirthValue,
                ["dd-MMM-yyyy", "dd-MM-yyyy"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var dateOfBirth))
        {
            return new IdentityProfileSearchResult(null, $"The date of birth in the {identityType} record has an unsupported format.");
        }

        byte[] photo;
        try
        {
            photo = Convert.FromBase64String(photoValue);
        }
        catch (FormatException)
        {
            return new IdentityProfileSearchResult(null, $"The provider returned an invalid {identityType} photo.");
        }

        if (photo.Length == 0)
        {
            return new IdentityProfileSearchResult(null, $"The {identityType} photo is empty.");
        }

        if (photo.Length > 5_000_000)
        {
            return new IdentityProfileSearchResult(null, $"The {identityType} photo exceeds the supported size.");
        }

        if (!HasSupportedImageSignature(photo))
        {
            return new IdentityProfileSearchResult(null, $"The provider returned an unsupported {identityType} photo format.");
        }

        return new IdentityProfileSearchResult(
            new IdentityProfileResult(firstName, lastName, dateOfBirth, photo),
            null);
    }

    // Checks that the provider returned a JPEG or PNG image:
    // JPEG: FF D8 FF
    // PNG: 89 50 4E 47 0D 0A 1A 0A
    private static bool HasSupportedImageSignature(byte[] bytes) =>
        (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
        || (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47
            && bytes[4] == 0x0d && bytes[5] == 0x0a && bytes[6] == 0x1a && bytes[7] == 0x0a);

    private static string? GetPropertyValue(JsonElement element, string propertyName) =>
        TryGetPropertyValue(element, propertyName, out var value) ? value : null;

    private static bool TryGetPropertyValue(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }

}

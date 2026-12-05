using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class KycOptions
{
    public string VeripineApiKey { get; set; } = string.Empty;
    public string VeripineNinEndpoint { get; set; } = "https://veripine.com/api/nin-verification";
    public string VeripineBvnEndpoint { get; set; } = "https://veripine.com/api/bvn-verification";
    public string AwsRegion { get; set; } = "eu-west-2";
    public float FaceComparisonThreshold { get; set; } = 80f;
}

public class VeripineUserVerificationProvider : IUserVerificationProvider
{
    private readonly HttpClient _httpClient;
    private readonly IAmazonRekognition _rekognition;
    private readonly KycOptions _options;
    private readonly ILogger<VeripineUserVerificationProvider> _logger;

    public VeripineUserVerificationProvider(
        HttpClient httpClient,
        IAmazonRekognition rekognition,
        IOptions<KycOptions> options,
        ILogger<VeripineUserVerificationProvider> logger)
    {
        _httpClient = httpClient;
        _rekognition = rekognition;
        _options = options.Value;
        _logger = logger;
    }

    public Task<EntityVerificationResult> VerifyNin(IdentityVerificationSubmission submission) =>
        VerifyIdentity(submission, isBvn: false);

    public Task<EntityVerificationResult> VerifyBvn(IdentityVerificationSubmission submission) =>
        VerifyIdentity(submission, isBvn: true);

    private async Task<EntityVerificationResult> VerifyIdentity(
        IdentityVerificationSubmission submission,
        bool isBvn)
    {
        var identityType = isBvn ? "BVN" : "NIN";

        if (string.IsNullOrWhiteSpace(_options.VeripineApiKey))
        {
            throw new InvalidOperationException("Kyc:VeripineApiKey is not configured.");
        }

        object verificationRequest = isBvn
            ? new { bvn = submission.IdentityNumber, consent = true }
            : new { nin = submission.IdentityNumber, consent = true };
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            isBvn ? _options.VeripineBvnEndpoint : _options.VeripineNinEndpoint)
        {
            Content = JsonContent.Create(verificationRequest)
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _options.VeripineApiKey);

        using var response = await _httpClient.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Veripine {IdentityType} verification returned HTTP status {StatusCode}: {ResponseBody}.",
                identityType,
                response.StatusCode,
                await response.Content.ReadAsStringAsync());
        }
        response.EnsureSuccessStatusCode();
        await using var responseStream = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(responseStream);

        var root = document.RootElement;
        if (!TryGetPropertyValue(root, "status", out var status)
            || !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
        {
            return VerificationFailed(GetPropertyValue(root, "message") ?? $"{identityType} verification was rejected by Veripine.");
        }

        if (!root.TryGetProperty("data", out var responseData)
            || !responseData.TryGetProperty("data", out var profile)
            || profile.ValueKind != JsonValueKind.Object)
        {
            return VerificationFailed($"Veripine returned an unrecognized {identityType} data structure.");
        }

        var firstName = GetPropertyValue(profile, isBvn ? "firstName" : "firstname");
        var surname = GetPropertyValue(profile, isBvn ? "lastName" : "surname");
        var birthDateValue = GetPropertyValue(profile, isBvn ? "dateOfBirth" : "birthdate");
        var providerPhotoValue = GetPropertyValue(profile, isBvn ? "base64Image" : "photo");

        if (string.IsNullOrWhiteSpace(firstName)
            || string.IsNullOrWhiteSpace(surname)
            || string.IsNullOrWhiteSpace(birthDateValue)
            || string.IsNullOrWhiteSpace(providerPhotoValue))
        {
            return VerificationFailed($"Veripine's {identityType} record is missing required identity or photo data.");
        }

        var idName = $"{firstName} {surname}";
        if (!string.Equals(NormalizeName(idName), NormalizeName(submission.Name), StringComparison.OrdinalIgnoreCase))
        {
            return VerificationFailed($"The submitted name does not match the {identityType} record.");
        }

        if (!DateOnly.TryParseExact(
                birthDateValue,
            ["dd-MMM-yyyy", "dd-MM-yyyy"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var ninDateOfBirth)
            || ninDateOfBirth != submission.DateOfBirth)
        {
            return VerificationFailed($"The submitted date of birth does not match the {identityType} record.");
        }

        byte[] ninPhoto;
        try
        {
            ninPhoto = Convert.FromBase64String(providerPhotoValue);
        }
        catch (FormatException)
        {
            return VerificationFailed($"Veripine returned an invalid {identityType} photo.");
        }

        if (ninPhoto.Length == 0)
        {
            return VerificationFailed($"The {identityType} photo is empty.");
        }

        if (ninPhoto.Length > 5_000_000)
        {
            return VerificationFailed($"The {identityType} photo exceeds the supported image size.");
        }

        if (!HasSupportedImageSignature(ninPhoto) || !HasSupportedImageSignature(submission.Photo))
        {
            return VerificationFailed("Both photos must be valid JPEG or PNG images.");
        }

        if (!await HasSingleFace(submission.Photo))
        {
            return VerificationFailed("The submitted photo must contain exactly one detectable face.");
        }

        _logger.LogInformation(
            "Comparing submitted and provider {IdentityType} photos with Rekognition.",
            identityType);
        var comparison = await _rekognition.CompareFacesAsync(new CompareFacesRequest
        {
            SourceImage = new Image { Bytes = new MemoryStream(ninPhoto) },
            TargetImage = new Image { Bytes = new MemoryStream(submission.Photo) },
            SimilarityThreshold = _options.FaceComparisonThreshold
        });

        var bestMatch = comparison.FaceMatches?
            .OrderByDescending(match => match.Similarity)
            .FirstOrDefault();
        if (bestMatch is null)
        {
            return VerificationFailed($"The submitted photo does not match the {identityType} photo.");
        }

        return new EntityVerificationResult
        {
            status = VerificationStatus.Verified,
            message = $"Verification successful. {identityType} name, date of birth, and face were successfully verified."
        };
    }

    private async Task<bool> HasSingleFace(byte[] imageBytes)
    {
        var detected = await _rekognition.DetectFacesAsync(new DetectFacesRequest
        {
            Image = new Image { Bytes = new MemoryStream(imageBytes) }
        });

        return detected.FaceDetails?.Count == 1
            && detected.FaceDetails[0].Confidence >= 80f;
    }

    private static string NormalizeName(string name) =>
        string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Checks the image signature before sending it to Rekognition:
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

    private static EntityVerificationResult VerificationFailed(string message) => new()
    {
        status = VerificationStatus.Failed,
        message = message
    };
}

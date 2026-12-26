using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Microsoft.Extensions.Options;

public sealed class RekognitionOptions
{
    public string AwsRegion { get; set; } = "eu-west-2";
    public float FaceComparisonThreshold { get; set; } = 80f;
}

public class RekognitionProvider : IRekognitionProvider
{
    private readonly IAmazonRekognition _rekognition;
    private readonly RekognitionOptions _options;

    public RekognitionProvider(
        IAmazonRekognition rekognition,
        IOptions<RekognitionOptions> options)
    {
        _rekognition = rekognition;
        _options = options.Value;
    }

    public async Task<bool> HasSingleFace(byte[] imageBytes)
    {
        using var imageStream = new MemoryStream(imageBytes);
        var detected = await _rekognition.DetectFacesAsync(new DetectFacesRequest
        {
            Image = new Image { Bytes = imageStream }
        });

        return detected.FaceDetails?.Count == 1
            && detected.FaceDetails[0].Confidence >= 80f;
    }

    public async Task<bool> FacesMatch(byte[] sourceImage, byte[] targetImage)
    {
        using var sourceStream = new MemoryStream(sourceImage);
        using var targetStream = new MemoryStream(targetImage);
        var comparison = await _rekognition.CompareFacesAsync(new CompareFacesRequest
        {
            SourceImage = new Image { Bytes = sourceStream },
            TargetImage = new Image { Bytes = targetStream },
            SimilarityThreshold = _options.FaceComparisonThreshold
        });

        return comparison.FaceMatches?.Any() == true;
    }
}
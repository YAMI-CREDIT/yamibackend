public interface IRekognitionProvider
{
    Task<bool> HasSingleFace(byte[] imageBytes);
    Task<bool> FacesMatch(byte[] sourceImage, byte[] targetImage);
}
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

/// <summary>Contains the NIN or BVN to search with the identity provider.</summary>
public sealed record IdentitySearchRequest
{
    [Required]
    public required string identityNumber { get; set; }
}

public class VerifyPhotoRequest
{
    public Guid searchId { get; set; }
    required public IFormFile photo { get; set; }
}
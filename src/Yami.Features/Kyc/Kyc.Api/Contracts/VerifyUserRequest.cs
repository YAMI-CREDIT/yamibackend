using Microsoft.AspNetCore.Http;

public class VerifyUserRequest
{
    required public string identityType { get; set; }   // "nin" | "bvn"
    required public string identityNumber { get; set; }
    required public string name { get; set; }
    required public string dateOfBirth { get; set; }
    required public IFormFile photo { get; set; }
}

public interface IUserVerificationProvider
{
    Task<IdentityProfileSearchResult> SearchNin(string identityNumber);
    Task<IdentityProfileSearchResult> SearchBvn(string identityNumber);
}

public sealed record IdentityProfileSearchResult(
    IdentityProfileResult? Profile,
    string? Message);

public sealed record IdentityProfileResult(
    string FirstName,
    string LastName,
    DateOnly DateOfBirth,
    byte[] Photo);

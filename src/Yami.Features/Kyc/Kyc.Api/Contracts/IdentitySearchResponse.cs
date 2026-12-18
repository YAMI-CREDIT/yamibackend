/// <summary>Identity details returned by a successful NIN or BVN search.</summary>
public sealed record IdentitySearchResponse(
    Guid searchId,
    string identityType,
    string firstName,
    string lastName,
    DateOnly dateOfBirth);
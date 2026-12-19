// This interface is a CONTRACT. It says "any UserService must be able
// to do this," without saying HOW. This is what lets us swap
// implementations later (e.g. a fake one for tests) without touching
// the controller at all.
public interface IUserService
{
    // These methods are implemented in UserService.cs
    Task<User?> RegisterUser(
        string phone, string name, string userSubId, string? dateOfBirth,
        string? email, bool termsAccepted=true, string? area=null,
        string? identityType=null, string? identityNumber=null,
        string? userType=null);
    Task<User?> GetUser(Guid id);
    Task<User?> GetUserBySub(string sub);
    Task<User?> GetUserByPhone(string phone);
    Task<Invitation?> GetPendingInvitationByPhone(string phone);
    Task SetVerified(
        Guid id,
        string dateOfBirth,
        string identityType,
        string identityNumber,
        string name);
    Task<Invitation?> InviteToAgreement(string phone, Guid agreementId, Guid invitedBy, Guid preAllocatedId);
    Task<bool> InviteByPhone(string phone, Guid invitedBy);
    Task<bool> InviteByEmail(string email, Guid invitedBy);
}
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/users")]
public class RegisterUserController : ControllerBase
{
    private readonly IUserService _userService;
    private readonly IBusinessService _businessService;
    private readonly ILogger<RegisterUserController> _logger;

    public RegisterUserController(
        IUserService userService,
        IBusinessService businessService,
        ILogger<RegisterUserController> logger)
    {
        _userService = userService;
        _businessService = businessService;
        _logger = logger;
    }
    
    [HttpPost]
    [Authorize(Policy = "RegistrationToken")]
    [ProducesResponseType(typeof(RegisterUserResponse), StatusCodes.Status201Created)]
    public async Task<IActionResult> Register(
        [FromBody] RegisterUserRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            _logger.LogDebug("Idempotency-Key {IdempotencyKey} received on Register.", idempotencyKey);
        }

        // DEBUG: To see every item returned from cognito during authentication verification    
        // foreach (var claim in User.Claims)
        // {
        //     Console.WriteLine($"{claim.Type} = {claim.Value}");
        // }

        // These come from the verified ID token's claims, not from the request body.
        var sub = User.FindFirst("sub")?.Value;
        var phoneNumber = User.FindFirst("phone_number")?.Value;

        if (sub is null)
        {
            return Unauthorized(new { error = "sub cannot be empty" });
        }

        var phoneNumberVerified = User.FindFirst("phone_number_verified")?.Value;
        if (!bool.TryParse(phoneNumberVerified, out var isPhoneNumberVerified) || !isPhoneNumberVerified)
        {
            return Unauthorized(new { error = "Phone number must be verified by the auth provider before registration." });
        }

        if (phoneNumber != request.phone)
        {
            return  Unauthorized(new { error = "invalid credentials. Unable to validate phone number" });
        }

        string phone = request.phone;
        string name = request.name;
        string? email = request.email;
        string? dateOfBirth = request.dateOfBirth;
        bool termsAccepted = true;

        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { error = "phone number and name are required." });
        }


        var newUser = await _userService.RegisterUser(
            phone, name, sub, dateOfBirth, email, termsAccepted);

        // I would not expect us to fufil this condition as cognito should not allow
        // the registration in the first place.
        if (newUser is null)
        {
            return Conflict(new { error = $"This phone number '{phone}' is already registered." });
        }

        Business? newBusiness = null;

        // Business registration fields. Kept together so this block can be
        // extracted into its own endpoint later.
        string? businessName = null;
        string? cacNo = null;
        string? area = null;

        if (!string.IsNullOrWhiteSpace(businessName))
        {
            // string name = businessName;
            Guid userId = newUser.id;
            string? registrationNo = cacNo;
            newBusiness = await _businessService.RegisterBusiness(
                businessName, userId, registrationNo, area
            );

            if (newBusiness is null)
            {
                return Conflict(new {
                    error = $"User registered, but the business '{businessName}' was previously registered.",
                    userId = newUser.id,
                    business = businessName
                });
            }

        }

        var response = new RegisterUserResponse
        {
            userCreated = true,
            userId = newUser.id,
        };

        return StatusCode(201, response);
    }
}
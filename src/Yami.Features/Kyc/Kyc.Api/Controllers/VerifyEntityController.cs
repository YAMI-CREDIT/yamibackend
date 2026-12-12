using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Globalization;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/kyc")]
public class VerifyEntityController : ControllerBase
{
    private readonly IKycService _kycService;
    private readonly IUserService _userService;
    private readonly IBusinessService _businessService;
    private readonly ILogger<VerifyEntityController> _logger;

    public VerifyEntityController(
        IKycService kycService,
        IUserService userService,
        IBusinessService businessService,
        ILogger<VerifyEntityController> logger)
    {
        _kycService = kycService;
        _userService = userService;
        _businessService = businessService;
        _logger = logger;
    }

    [HttpPost("user")]
    [Authorize]         // Ensures the authorization middleware has run before the rest of the code continues
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6_000_000)]
    [ProducesResponseType(typeof(VerifyEntityResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> VerifyUser(
        [FromForm] VerifyUserRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            _logger.LogDebug("Idempotency-Key {IdempotencyKey} received on VerifyUser.", idempotencyKey);
        }

        var sub = User.FindFirst("sub")?.Value;

        if (sub is null)
        {
            return Unauthorized(new { error = "Sub cannot be empty. Unable to verify the auth claim." });
        }

        var user = await _userService.GetUserBySub(sub);

        if (user is null)
        {
            return NotFound(new { error = "No user record found for the authenticated claim." });
        }

        if (user.userSubId != sub)
        {
            return Unauthorized(new { error = "The authenticated user does not match the record." });
        }

        var id = user.id;
        string identityType = request.identityType;
        string identityNumber = request.identityNumber;

        if (string.IsNullOrWhiteSpace(identityType) || string.IsNullOrWhiteSpace(identityNumber))
        {
            return BadRequest(new { error = "identityType (nin/bvn) and identityNumber are required to verify a user." });
        }

        if (identityType != "nin" && identityType != "bvn")
        {
            return BadRequest(new {
                error = $"Invalid identity type for user: {identityType}. Allowed types: 'nin', 'bvn'." });
        }


        if (string.IsNullOrWhiteSpace(request.name)
            || string.IsNullOrWhiteSpace(request.dateOfBirth)
            || request.photo is null)
        {
            return BadRequest(new { error = "name, dateOfBirth, and photo are required for identity verification." });
        }

        if (request.photo.Length == 0 || request.photo.Length > 5_000_000)
        {
            return BadRequest(new { error = "photo must be a non-empty image no larger than 5 MB." });
        }

        if (!DateOnly.TryParseExact(
            request.dateOfBirth,
            ["dd-MM-yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var dateOfBirth))
        {
            return BadRequest(new { error = "dateOfBirth must use dd-MM-yyyy format." });
        }

        await using var photoStream = request.photo.OpenReadStream();
        using var photoBuffer = new MemoryStream();
        await photoStream.CopyToAsync(photoBuffer);
        var photo = photoBuffer.ToArray();

        var result = identityType == "bvn"
            ? await _kycService.VerifyUserBvn(id, identityNumber, request.name.Trim(), dateOfBirth, photo)
            : await _kycService.VerifyUserNin(id, identityNumber, request.name.Trim(), dateOfBirth, photo);

        var response = new VerifyEntityResponse
        {
            verificationStatus = result.status.ToString(),
            message = result.message
        };

        // The provider runs in the background; So this endpoint always returns 202 once verification has started.
        return Accepted(response);
    }

    [HttpPost("business")]
    [Authorize]         // Ensures the authorization middleware has run before the rest of the code continues
    [ProducesResponseType(typeof(VerifyEntityResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> VerifyBusiness(
        [FromBody] VerifyBusinessRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            _logger.LogDebug("Idempotency-Key {IdempotencyKey} received on VerifyBusiness.", idempotencyKey);
        }

        // These come from the verified ID token's claims, not from the request body.
        var sub = User.FindFirst("sub")?.Value;

        if (sub is null)
        {
            return Unauthorized(new { error = "Sub cannot be empty. Unable to verify the auth claim." });
        }

        // Resolve the authenticated user from the sub claim.
        var user = await _userService.GetUserBySub(sub);
        if (user is null)
        {
            return NotFound(new { error = "No user record found for the authenticated claim." });
        }

        Guid businessId = request.businessId;
        string cacNumber = request.cacNumber;

        if (businessId == Guid.Empty || string.IsNullOrWhiteSpace(cacNumber))
        {
            return BadRequest(new { error = "businessId and cacNumber are required to verify a business." });
        }

        // Verify the business exists and belongs to the authenticated user.
        var business = await _businessService.GetBusiness(businessId);

        if (business is null)
        {
            return NotFound(new { error = $"Business '{businessId}' not found." });
        }

        if (business.userId != user.id)
        {
            return Unauthorized(new { error = "You are not authorized to verify this business." });
        }

        // var result = await _kycService.VerifyBusinessCac(
        //     businessId, cacNumber);
        // var response = new VerifyEntityResponse
        // {
        //     verificationStatus = result.status.ToString(),
        //     message = result.message
        // };
        // return Accepted(response);

        return NotFound(new VerifyEntityResponse
        {
            verificationStatus = "NotConfigured",
            message = "Business verification is not configured at this time."
        });
    }
}
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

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

    [HttpPost("nin-search")]
    [Authorize]
    [ProducesResponseType(typeof(IdentitySearchResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> SearchNin(
        [FromBody] IdentitySearchRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey) =>
        SearchIdentity(request, "nin", idempotencyKey);

    [HttpPost("bvn-search")]
    [Authorize]
    [ProducesResponseType(typeof(IdentitySearchResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> SearchBvn(
        [FromBody] IdentitySearchRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey) =>
        SearchIdentity(request, "bvn", idempotencyKey);

    [HttpPost("photo-verification")]
    [Authorize]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(6_000_000)]
    [ProducesResponseType(typeof(VerifyEntityResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> VerifyPhoto(
        [FromForm] VerifyPhotoRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            _logger.LogDebug("Idempotency-Key {IdempotencyKey} received on photo verification.", idempotencyKey);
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

        if (request.searchId == Guid.Empty || request.photo is null
            || request.photo.Length == 0 || request.photo.Length > 5_000_000)
        {
            return BadRequest(new { error = "A valid searchId and photo no larger than 5 MB are required." });
        }

        await using var photoStream = request.photo.OpenReadStream();
        using var photoBuffer = new MemoryStream();
        await photoStream.CopyToAsync(photoBuffer);

        var result = await _kycService.VerifyPhoto(user.id, request.searchId, photoBuffer.ToArray());
        if (result is null)
        {
            return NotFound(new { error = "The identity search was not found, has expired, or was already used." });
        }

        return Ok(new VerifyEntityResponse
        {
            verificationStatus = result.status.ToString(),
            message = result.message
        });
    }

    private async Task<IActionResult> SearchIdentity(
        IdentitySearchRequest request,
        string identityType,
        string? idempotencyKey)
    {
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            _logger.LogDebug(
                "Idempotency-Key {IdempotencyKey} received on {IdentityType} search.",
                idempotencyKey,
                identityType);
        }

        var sub = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(sub))
        {
            return Unauthorized(new { error = "sub cannot be empty. Unable to verify the auth claim." });
        }

        var user = await _userService.GetUserBySub(sub);
        if (user is null)
        {
            return NotFound(new { error = "No user record found for the authenticated claim." });
        }

        var result = identityType == "nin"
            ? await _kycService.SearchUserNin(user.id, request.identityNumber)
            : await _kycService.SearchUserBvn(user.id, request.identityNumber);

        if (result.Result is null)
        {
            return UnprocessableEntity(new
            {
                error = result.Message ?? $"The {identityType.ToUpperInvariant()} record could not be retrieved."
            });
        }

        return Ok(new IdentitySearchResponse(
            result.Result.SearchId,
            result.Result.IdentityType,
            result.Result.FirstName,
            result.Result.LastName,
            result.Result.DateOfBirth));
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
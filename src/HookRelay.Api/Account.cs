using System.Net.Mail;
using System.Security.Claims;
using System.Text;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal static class Account
{
    private const string DisplayNameClaim = "display_name";

    public static void MapAccount(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Authentication")
            .AddEndpointFilter<CsrfFilter>();

        auth.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));
        auth.MapPost("/register", Register).RequireRateLimiting("auth");
        auth.MapPost("/login", Login).RequireRateLimiting("auth");
        auth.MapPost("/logout", async (SignInManager<IdentityUser<Guid>> signIn) =>
        {
            await signIn.SignOutAsync();
            return Results.NoContent();
        }).RequireAuthorization();
        auth.MapPost("/verify-email", VerifyEmail).RequireRateLimiting("auth");
        auth.MapPost("/resend-verification", ResendVerification).RequireRateLimiting("auth");
        auth.MapPost("/forgot-password", ForgotPassword).RequireRateLimiting("auth");
        auth.MapPost("/reset-password", ResetPassword).RequireRateLimiting("auth");
        auth.MapGet("/me", CurrentUser).RequireAuthorization();
        auth.MapPatch("/me", UpdateProfile).RequireAuthorization();
        auth.MapPost("/accept-invitation", OrganizationRoutes.AcceptInvitation)
            .RequireAuthorization().RequireRateLimiting("management");
    }

    private static async Task<IResult> Register(Registration body, UserManager<IdentityUser<Guid>> users,
        RelayDbContext db, AccountMail mail, CancellationToken token)
    {
        if (!TryEmail(body.Email, out var email))
            return ApiResults.Invalid("email", "Enter a valid email address.");
        var name = body.DisplayName?.Trim() ?? "";
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("displayName", "Enter a display name of 1–100 characters.");
        if (body.Password is null || body.Password.Length is < 12 or > 256)
            return ApiResults.Invalid("password", "Use 12–256 characters.");
        if (await users.FindByEmailAsync(email) is not null)
            return Results.Accepted();

        var user = new IdentityUser<Guid> { Id = Guid.NewGuid(), UserName = email, Email = email };
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        try
        {
            var created = await users.CreateAsync(user, body.Password);
            if (!created.Succeeded)
                return created.Errors.Any(error => error.Code is "DuplicateEmail" or "DuplicateUserName")
                    ? Results.Accepted()
                    : IdentityErrors(created);
            var named = await users.AddClaimAsync(user, new Claim(DisplayNameClaim, name));
            if (!named.Succeeded)
                return IdentityErrors(named);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateException exception) when
            (exception.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Results.Accepted();
        }
        await SendVerification(user, users, mail, token);
        return Results.Accepted();
    }

    private static async Task<IResult> Login(LoginRequest body, UserManager<IdentityUser<Guid>> users,
        SignInManager<IdentityUser<Guid>> signIn, RelayDbContext db, HttpContext context, CancellationToken token)
    {
        if (!TryEmail(body.Email, out var email) || body.Password is null || body.Password.Length > 256)
            return ApiResults.Problem(401, "Invalid credentials or email verification required.");
        var user = await users.FindByEmailAsync(email);
        if (user is null)
            return ApiResults.Problem(401, "Invalid credentials or email verification required.");
        var signedIn = await signIn.PasswordSignInAsync(user, body.Password, isPersistent: false, lockoutOnFailure: true);
        var organizationIds = await db.Memberships.Where(membership => membership.UserId == user.Id)
            .Select(membership => membership.OrganizationId).ToListAsync(token);
        db.AuditLogs.AddRange(organizationIds.Select(organizationId => new AuditLog
        {
            OrganizationId = organizationId,
            ActorId = user.Id,
            Action = signedIn.Succeeded ? "account.login" : "account.login_denied",
            ResourceType = "account",
            ResourceId = user.Id.ToString(),
            Context = context.TraceIdentifier
        }));
        await db.SaveChangesAsync(token);

        return signedIn.Succeeded
            ? Results.Ok(await BuildProfile(user, users, db, token))
            : ApiResults.Problem(401, "Invalid credentials or email verification required.");
    }

    private static async Task<IResult> VerifyEmail(TokenRequest body, UserManager<IdentityUser<Guid>> users)
    {
        if (!TryEmail(body.Email, out var email) || DecodeToken(body.Token) is not { } token)
            return ApiResults.Invalid("token", "Verification link is invalid or expired.");
        var user = await users.FindByEmailAsync(email);
        if (user is null)
            return ApiResults.Invalid("token", "Verification link is invalid or expired.");
        var confirmed = await users.ConfirmEmailAsync(user, token);
        return confirmed.Succeeded ? Results.NoContent() :
            ApiResults.Invalid("token", "Verification link is invalid or expired.");
    }

    private static async Task<IResult> ResendVerification(EmailRequest body, UserManager<IdentityUser<Guid>> users,
        AccountMail mail, CancellationToken cancellationToken)
    {
        if (TryEmail(body.Email, out var email) && await users.FindByEmailAsync(email) is { EmailConfirmed: false } user)
            await SendVerification(user, users, mail, cancellationToken);
        return Results.Accepted();
    }

    private static async Task<IResult> ForgotPassword(EmailRequest body, UserManager<IdentityUser<Guid>> users,
        AccountMail mail, CancellationToken cancellationToken)
    {
        if (TryEmail(body.Email, out var email) && await users.FindByEmailAsync(email) is { EmailConfirmed: true } user)
        {
            var token = EncodeToken(await users.GeneratePasswordResetTokenAsync(user));
            await mail.SendAsync("reset-password", user.Email!, "/reset-password", token, cancellationToken);
        }
        return Results.Accepted();
    }

    private static async Task<IResult> ResetPassword(ResetRequest body, UserManager<IdentityUser<Guid>> users)
    {
        if (!TryEmail(body.Email, out var email) || DecodeToken(body.Token) is not { } token)
            return ApiResults.Invalid("token", "Password reset link is invalid or expired.");
        if (body.Password is null || body.Password.Length is < 12 or > 256)
            return ApiResults.Invalid("password", "Use 12–256 characters.");
        if (await users.FindByEmailAsync(email) is not { EmailConfirmed: true } user)
            return ApiResults.Invalid("token", "Password reset link is invalid or expired.");
        var result = await users.ResetPasswordAsync(user, token, body.Password);
        if (result.Succeeded)
            return Results.NoContent();
        return result.Errors.Any(error => error.Code == "InvalidToken")
            ? ApiResults.Invalid("token", "Password reset link is invalid or expired.")
            : IdentityErrors(result);
    }

    private static async Task<IResult> CurrentUser(HttpContext context, UserManager<IdentityUser<Guid>> users,
        RelayDbContext db, CancellationToken token)
    {
        var user = await users.GetUserAsync(context.User);
        return user is not null ? Results.Ok(await BuildProfile(user, users, db, token)) : Results.Unauthorized();
    }

    private static async Task<IResult> UpdateProfile(ProfileRequest body, HttpContext context, RelayDbContext db,
        UserManager<IdentityUser<Guid>> users, SignInManager<IdentityUser<Guid>> signIn, CancellationToken token)
    {
        var name = body.DisplayName?.Trim() ?? "";
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("displayName", "Enter a display name of 1–100 characters.");
        if (await users.GetUserAsync(context.User) is not { } user)
            return Results.Unauthorized();
        var oldClaim = (await users.GetClaimsAsync(user)).FirstOrDefault(claim => claim.Type == DisplayNameClaim);
        var newClaim = new Claim(DisplayNameClaim, name);
        var result = oldClaim is null
            ? await users.AddClaimAsync(user, newClaim)
            : await users.ReplaceClaimAsync(user, oldClaim, newClaim);
        if (!result.Succeeded)
            return IdentityErrors(result);
        await signIn.RefreshSignInAsync(user);
        return Results.Ok(await BuildProfile(user, users, db, token));
    }

    private static async Task<object> BuildProfile(IdentityUser<Guid> user, UserManager<IdentityUser<Guid>> users,
        RelayDbContext db, CancellationToken token)
    {
        var claims = await users.GetClaimsAsync(user);
        var memberships = await (from membership in db.Memberships.AsNoTracking()
                                 join organization in db.Organizations on membership.OrganizationId equals organization.Id
                                 where membership.UserId == user.Id
                                 orderby organization.Name, organization.Id
                                 select new { organization.Id, organization.Name, organization.Slug, membership.Role }).ToListAsync(token);
        return new
        {
            user.Id,
            user.Email,
            user.EmailConfirmed,
            DisplayName = claims.FirstOrDefault(claim => claim.Type == DisplayNameClaim)?.Value ?? user.Email,
            Organizations = memberships.Select(membership =>
                new { membership.Id, membership.Name, membership.Slug, Role = membership.Role.ToString() })
        };
    }

    private static Task SendVerification(IdentityUser<Guid> user, UserManager<IdentityUser<Guid>> users,
        AccountMail mail, CancellationToken token) =>
        SendVerificationCore(user, users, mail, token);

    private static async Task SendVerificationCore(IdentityUser<Guid> user, UserManager<IdentityUser<Guid>> users,
        AccountMail mail, CancellationToken token)
    {
        var confirmationToken = EncodeToken(await users.GenerateEmailConfirmationTokenAsync(user));
        await mail.SendAsync("verify-email", user.Email!, "/verify-email", confirmationToken, token);
    }

    internal static bool TryEmail(string? input, out string email)
    {
        email = input?.Trim() ?? "";
        return email.Length <= 254 && MailAddress.TryCreate(email, out var mail) && mail.Address == email;
    }

    internal static void MapDevelopmentMail(this RouteGroupBuilder routes) => routes
        .MapGet("/development/mail", (string email, AccountMail mail) => Results.Ok(mail.Read(email)))
        .WithTags("Development");

    private static IResult IdentityErrors(IdentityResult result) => Results.ValidationProblem(
        new Dictionary<string, string[]> { ["account"] = result.Errors.Select(error => error.Description).ToArray() });

    private static string EncodeToken(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    private static string? DecodeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096)
            return null;
        try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token)); }
        catch (FormatException) { return null; }
    }

    internal sealed record Registration(string? Email, string? Password, string? DisplayName);
    internal sealed record LoginRequest(string? Email, string? Password);
    internal sealed record EmailRequest(string? Email);
    internal sealed record TokenRequest(string? Email, string? Token);
    internal sealed record ResetRequest(string? Email, string? Token, string? Password);
    internal sealed record ProfileRequest(string? DisplayName);
}

internal sealed record CapturedMail(string Kind, string Email, string Url, DateTimeOffset CreatedAt);

internal sealed class AccountMail(IConfiguration configuration, IWebHostEnvironment environment, ILogger<AccountMail> logger)
{
    private readonly object _gate = new();
    private readonly Queue<CapturedMail> _captured = new();

    public CapturedMail[] Read(string email)
    {
        lock (_gate)
            return _captured.Reverse().Where(item => item.CreatedAt > DateTimeOffset.UtcNow.AddHours(-4) &&
                string.Equals(item.Email, email, StringComparison.OrdinalIgnoreCase)).Take(10).ToArray();
    }

    public async Task SendAsync(string kind, string email, string path, string token, CancellationToken cancellationToken)
    {
        var capture = environment.IsDevelopment() && configuration.GetValue("Mail:CaptureDevelopment", true);
        var baseAddress = configuration["Mail:PublicBaseUrl"];
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var publicBase) ||
            publicBase.Scheme != Uri.UriSchemeHttps && !capture)
        {
            logger.LogWarning("Account mail skipped because Mail:PublicBaseUrl is missing or invalid.");
            return;
        }
        var url = QueryHelpers.AddQueryString(new Uri(publicBase, path).AbsoluteUri,
            new Dictionary<string, string?> { ["email"] = email, ["token"] = token });
        if (capture)
        {
            lock (_gate)
            {
                if (_captured.Count >= 200)
                    _captured.Dequeue();
                _captured.Enqueue(new CapturedMail(kind, email, url, DateTimeOffset.UtcNow));
            }
            return;
        }
        var host = configuration["Mail:Host"];
        var from = configuration["Mail:From"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from))
        {
            logger.LogWarning("Account mail skipped because SMTP is unconfigured.");
            return;
        }
        using var smtp = new SmtpClient(host, configuration.GetValue("Mail:Port", 587))
        {
            EnableSsl = configuration.GetValue("Mail:EnableTls", true)
        };
        if (configuration["Mail:User"] is { Length: > 0 } user)
            smtp.Credentials = new System.Net.NetworkCredential(user, configuration["Mail:Password"]);
        var subject = kind switch
        {
            "verify-email" => "Verify your HookRelay email",
            "reset-password" => "Reset your HookRelay password",
            _ => "Join a HookRelay organization"
        };
        using var message = new MailMessage(from, email, subject, $"{subject} using this link:\n\n{url}");
        try
        {
            await smtp.SendMailAsync(message, cancellationToken);
        }
        catch (SmtpException exception)
        {
            logger.LogWarning("Account mail delivery failed with SMTP status {Status}.", exception.StatusCode);
        }
    }
}

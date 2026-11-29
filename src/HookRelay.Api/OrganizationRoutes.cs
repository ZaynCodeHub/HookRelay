using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal static partial class OrganizationRoutes
{
    public static void MapOrganizationRoutes(this RouteGroupBuilder tenant)
    {
        tenant.MapGet("", Get).WithTags("Organizations");
        tenant.MapPatch("", Update).MinimumRole(OrganizationRole.Administrator).WithTags("Organizations");
        tenant.MapGet("/members", Members).WithTags("Team");
        tenant.MapPatch("/members/{userId:guid}", ChangeMember)
            .MinimumRole(OrganizationRole.Administrator).WithTags("Team");
        tenant.MapDelete("/members/{userId:guid}", RemoveMember)
            .MinimumRole(OrganizationRole.Administrator).WithTags("Team");
        tenant.MapGet("/invitations", Invitations).MinimumRole(OrganizationRole.Administrator).WithTags("Team");
        tenant.MapPost("/invitations", Invite).MinimumRole(OrganizationRole.Administrator).WithTags("Team");
        tenant.MapDelete("/invitations/{id:guid}", RevokeInvite)
            .MinimumRole(OrganizationRole.Administrator).WithTags("Team");
        tenant.MapGet("/audit", Audit).WithTags("Audit");
        tenant.MapGet("/notifications", Notifications).WithTags("Notifications");
        tenant.MapPost("/notifications/{id:guid}/read", ReadNotification).WithTags("Notifications");
    }

    internal static async Task<IResult> List(HttpContext context, RelayDbContext db, int? page, int? pageSize,
        CancellationToken token)
    {
        var userId = context.UserId();
        var memberships = from membership in db.Memberships.AsNoTracking()
                          join organization in db.Organizations on membership.OrganizationId equals organization.Id
                          where membership.UserId == userId
                          orderby organization.Name, organization.Id
                          select new
                          {
                              organization.Id,
                              organization.Name,
                              organization.Slug,
                              organization.CreatedAt,
                              Role = membership.Role.ToString()
                          };
        return await Management.PagedAsync(memberships, page, pageSize, token);
    }

    internal static async Task<IResult> Create(OrganizationRequest body, HttpContext context, RelayDbContext db,
        CancellationToken token)
    {
        var name = body.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("name", "Use an organization name of 1–100 characters.");
        var slugPart = SlugCharacters().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slugPart.Length == 0)
            slugPart = "organization";
        var organization = new Organization { Name = name };
        organization.Slug = $"{slugPart[..Math.Min(slugPart.Length, 50)]}-{organization.Id.ToString("N")[..12]}";
        db.Organizations.Add(organization);
        db.Memberships.Add(new OrganizationMembership
        {
            OrganizationId = organization.Id,
            UserId = context.UserId(),
            Role = OrganizationRole.Owner
        });
        db.AddAudit(context, organization.Id, "organization.created", "organization", organization.Id);
        await db.SaveChangesAsync(token);
        return Results.Created($"{Management.BasePath}/{organization.Id}", View(organization, OrganizationRole.Owner));
    }

    private static async Task<IResult> Get(Guid organizationId, HttpContext context, RelayDbContext db, CancellationToken token)
    {
        var organization = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(item => item.Id == organizationId, token);
        return organization is null ? ApiResults.Missing() : Results.Ok(View(organization, Management.Role(context)));
    }

    private static async Task<IResult> Update(Guid organizationId, OrganizationRequest body, HttpContext context,
        RelayDbContext db, CancellationToken token)
    {
        var name = body.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("name", "Use an organization name of 1–100 characters.");
        var organization = await db.Organizations.SingleOrDefaultAsync(item => item.Id == organizationId, token);
        if (organization is null)
            return ApiResults.Missing();
        organization.Name = name;
        db.AddAudit(context, organizationId, "organization.updated", "organization", organizationId);
        await db.SaveChangesAsync(token);
        return Results.Ok(View(organization, Management.Role(context)));
    }

    private static object View(Organization organization, OrganizationRole role) => new
    {
        organization.Id,
        organization.Name,
        organization.Slug,
        organization.CreatedAt,
        Role = role.ToString()
    };

    private static async Task<IResult> Members(Guid organizationId, RelayDbContext db,
        int? page, int? pageSize, string? search, CancellationToken token)
    {
        var pattern = Management.SearchPattern(search);
        return await Management.PagedAsync(from member in db.Memberships.AsNoTracking()
                                           join user in db.Users on member.UserId equals user.Id
                                           where member.OrganizationId == organizationId &&
                                                 (pattern == null || EF.Functions.ILike(user.Email!, pattern))
                                           orderby member.Role, user.Email, user.Id
                                           select new
                                           {
                                               Id = member.UserId,
                                               member.UserId,
                                               user.Email,
                                               DisplayName = db.UserClaims.Where(claim => claim.UserId == user.Id && claim.ClaimType == "display_name")
                                                   .Select(claim => claim.ClaimValue).FirstOrDefault() ?? user.Email,
                                               Role = member.Role.ToString(),
                                               member.CreatedAt
                                           }, page, pageSize, token);
    }

    private static Task<IResult> ChangeMember(Guid organizationId, Guid userId, RoleRequest body, HttpContext context,
        RelayDbContext db, CancellationToken token) => !ParseAssignableRole(body.Role, out var role)
            ? Task.FromResult(ApiResults.Invalid("role", "Choose Administrator, Developer or Viewer."))
            : ModifyMember(organizationId, userId, role, context, db, token);

    private static Task<IResult> RemoveMember(Guid organizationId, Guid userId, HttpContext context,
        RelayDbContext db, CancellationToken token) => ModifyMember(organizationId, userId, null, context, db, token);

    private static async Task<IResult> ModifyMember(Guid organizationId, Guid userId, OrganizationRole? role,
        HttpContext context, RelayDbContext db, CancellationToken token)
    {
        if (context.UserId() == userId)
            return ApiResults.Invalid("userId", "Your own membership cannot be changed here.");
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Organizations\" WHERE \"Id\" = {organizationId} FOR UPDATE", token);
        var actor = await db.Memberships.SingleOrDefaultAsync(member =>
            member.OrganizationId == organizationId && member.UserId == context.UserId(), token);
        var target = await db.Memberships.SingleOrDefaultAsync(member =>
            member.OrganizationId == organizationId && member.UserId == userId, token);
        if (actor is null || target is null)
            return ApiResults.Missing();
        if (actor.Role > OrganizationRole.Administrator || target.Role <= actor.Role || role <= actor.Role)
            return ApiResults.Forbidden();

        if (role is { } next)
            target.Role = next;
        else
            db.Memberships.Remove(target);
        db.AddAudit(context, organizationId, role is null ? "member.removed" : "member.role_changed", "member", userId);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    private static Task<IResult> Invitations(Guid organizationId, RelayDbContext db, int? page, int? pageSize,
        CancellationToken token) =>
        Management.PagedAsync(db.Invitations.AsNoTracking().Where(item => item.OrganizationId == organizationId)
            .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.Email,
                Role = item.Role.ToString(),
                item.CreatedAt,
                item.ExpiresAt,
                item.AcceptedAt
            }), page, pageSize, token);

    private static async Task<IResult> Invite(Guid organizationId, InvitationRequest body, HttpContext context,
        RelayDbContext db, AccountMail mail, CancellationToken token)
    {
        if (!Account.TryEmail(body.Email, out var email))
            return ApiResults.Invalid("email", "Enter a valid email address.");
        if (!ParseAssignableRole(body.Role, out var role) || role <= Management.Role(context))
            return ApiResults.Invalid("role", "Choose a role below your own organization role.");
        var normalizedEmail = email.ToUpperInvariant();
        if (await (from member in db.Memberships
                   join user in db.Users on member.UserId equals user.Id
                   where member.OrganizationId == organizationId && user.NormalizedEmail == normalizedEmail
                   select member.UserId).AnyAsync(token))
            return ApiResults.Problem(409, "This account is already a member.");

        var raw = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var invitation = new OrganizationInvitation
        {
            OrganizationId = organizationId,
            InvitedBy = context.UserId(),
            Email = normalizedEmail,
            Role = role,
            TokenHash = Publisher.Hash(raw),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(3)
        };
        db.Invitations.Add(invitation);
        db.AddAudit(context, organizationId, "member.invited", "invitation", invitation.Id);
        await db.SaveChangesAsync(token);
        await mail.SendAsync("team-invite", email, "/accept-invitation", raw, token);
        return Results.Created($"{Management.BasePath}/{organizationId}/invitations/{invitation.Id}",
            new { invitation.Id, Email = email, Role = role.ToString(), invitation.ExpiresAt });
    }

    internal static async Task<IResult> AcceptInvitation(InvitationAcceptRequest body, HttpContext context,
        UserManager<IdentityUser<Guid>> users, RelayDbContext db, CancellationToken token)
    {
        if (body.Token is not { Length: 43 } || await users.GetUserAsync(context.User) is not { EmailConfirmed: true } user)
            return ApiResults.Invalid("token", "Invitation is invalid or expired.");
        var hash = Publisher.Hash(body.Token);
        var info = await db.Invitations.AsNoTracking().Where(item => item.TokenHash == hash)
            .Select(item => new { item.OrganizationId, item.Id }).SingleOrDefaultAsync(token);
        if (info is null)
            return ApiResults.Invalid("token", "Invitation is invalid or expired.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Organizations\" WHERE \"Id\" = {info.OrganizationId} FOR UPDATE", token);
        var invitation = await db.Invitations.SingleOrDefaultAsync(item =>
            item.Id == info.Id && item.Email == user.NormalizedEmail &&
            item.AcceptedAt == null && item.ExpiresAt > DateTimeOffset.UtcNow, token);
        if (invitation is null)
            return ApiResults.Invalid("token", "Invitation is invalid or expired.");
        var inviter = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(member =>
            member.OrganizationId == invitation.OrganizationId && member.UserId == invitation.InvitedBy, token);
        if (inviter is null || inviter.Role > OrganizationRole.Administrator || inviter.Role >= invitation.Role)
            return ApiResults.Invalid("token", "Invitation is invalid or expired.");
        if (!await db.Memberships.AnyAsync(member =>
                member.OrganizationId == invitation.OrganizationId && member.UserId == user.Id, token))
            db.Memberships.Add(new OrganizationMembership
            { OrganizationId = invitation.OrganizationId, UserId = user.Id, Role = invitation.Role });
        invitation.AcceptedAt = DateTimeOffset.UtcNow;
        db.AddAudit(context, invitation.OrganizationId, "invitation.accepted", "invitation", invitation.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(new { invitation.OrganizationId });
    }

    private static async Task<IResult> RevokeInvite(Guid organizationId, Guid id, HttpContext context,
        RelayDbContext db, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Organizations\" WHERE \"Id\" = {organizationId} FOR UPDATE", token);
        var invitation = await db.Invitations.SingleOrDefaultAsync(item =>
            item.OrganizationId == organizationId && item.Id == id, token);
        if (invitation is null)
            return ApiResults.Missing();
        if (invitation.AcceptedAt is not null || invitation.Role <= Management.Role(context))
            return ApiResults.Forbidden();
        db.Invitations.Remove(invitation);
        db.AddAudit(context, organizationId, "invitation.revoked", "invitation", id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    private static Task<IResult> Audit(Guid organizationId, RelayDbContext db, int? page, int? pageSize,
        string? search, CancellationToken token)
    {
        var query = db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        if (Management.SearchPattern(search) is { } pattern)
            query = query.Where(item => EF.Functions.ILike(item.Action, pattern) ||
                EF.Functions.ILike(item.ResourceId, pattern));
        return Management.PagedAsync(query.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id),
            page, pageSize, token);
    }

    private static Task<IResult> Notifications(Guid organizationId, HttpContext context, RelayDbContext db,
        int? page, int? pageSize, CancellationToken token)
    {
        var userId = context.UserId();
        return Management.PagedAsync(db.Notifications.AsNoTracking().Where(item =>
            item.OrganizationId == organizationId && item.UserId == userId)
            .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id), page, pageSize, token);
    }

    private static async Task<IResult> ReadNotification(Guid organizationId, Guid id, HttpContext context, RelayDbContext db,
        CancellationToken token)
    {
        var userId = context.UserId();
        var now = DateTimeOffset.UtcNow;
        var changed = await db.Notifications.Where(item =>
                item.OrganizationId == organizationId && item.UserId == userId && item.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ReadAt, item => item.ReadAt ?? now), token);
        return changed == 0 ? ApiResults.Missing() : Results.NoContent();
    }

    private static bool ParseAssignableRole(string? input, out OrganizationRole role) =>
        Enum.TryParse(input, ignoreCase: true, out role) &&
        role is OrganizationRole.Administrator or OrganizationRole.Developer or OrganizationRole.Viewer;

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex SlugCharacters();

    internal sealed record OrganizationRequest(string? Name);
    internal sealed record RoleRequest(string? Role);
    internal sealed record InvitationRequest(string? Email, string? Role);
    internal sealed record InvitationAcceptRequest(string? Token);
}

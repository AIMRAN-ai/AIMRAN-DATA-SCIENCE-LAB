using System.Security.Claims;
using AIMRAN_Data_Science_Lab.Services.Auth;
using Microsoft.AspNetCore.SignalR;

namespace AIMRAN_Data_Science_Lab.Web.Hubs;

internal sealed class CollaborationAccess : IHubFilter
{
    private const string Header = "X-Aimran-Session";
    public static async Task Authenticate(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/collaborationhub"))
        {
            var (user, end) = await CollaborationSession.ResolveAsync(context.Request.Headers[Header]);
            if (user is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            context.User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("sub",user.UserId.ToString()), new Claim("name",user.Username),
                new Claim(ClaimTypes.NameIdentifier,user.UserId.ToString()),
                new Claim(ClaimTypes.Email,user.Email ?? ""), new Claim(ClaimTypes.Role,user.Role)
            ], "AIMRAN", "name", ClaimTypes.Role));
            using var registration = end.Register(context.Abort);
            await next(context);
            return;
        }
        await next(context);
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext,ValueTask<object?>> next)
    {
        var key = invocation.Context.GetHttpContext()?.Request.Headers[Header].ToString();
        var (user, _) = await CollaborationSession.ResolveAsync(key);
        if (user is null || user.UserId.ToString() != invocation.Context.UserIdentifier)
        {
            invocation.Context.Abort();
            throw new HubException("Sign in again.");
        }
        return await next(invocation);
    }
}

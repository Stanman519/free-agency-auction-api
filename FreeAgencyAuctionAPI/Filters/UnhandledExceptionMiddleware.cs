using System;
using System.Threading;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.Filters
{
    /// <summary>
    /// Last-chance handler: any exception an endpoint didn't catch is logged (with method + path,
    /// visible in `docker compose logs` / Dozzle), pinged to the GroupMe error bot at most once a
    /// minute so a crash loop can't spam the phone, and returned as a JSON ErrorResponse 500.
    /// </summary>
    public class UnhandledExceptionMiddleware
    {
        private static long _lastAlertTicks;
        public static TimeSpan AlertCooldown = TimeSpan.FromMinutes(1);

        private readonly RequestDelegate _next;
        private readonly ILogger<UnhandledExceptionMiddleware> _logger;

        public UnhandledExceptionMiddleware(RequestDelegate next, ILogger<UnhandledExceptionMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context, IGMBot gm)
        {
            try
            {
                await _next(context);
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                var route = $"{context.Request.Method} {context.Request.Path}";
                _logger.LogError(ex, "Unhandled exception on {Route}", route);

                if (ShouldAlert(DateTime.UtcNow))
                {
                    try
                    {
                        await gm.NotifyMflError(new BotMessage($"API 500 on {route}: {ex.GetType().Name}: {Truncate(ex.Message, 200)}", string.Empty));
                    }
                    catch (Exception alertEx)
                    {
                        _logger.LogWarning(alertEx, "Failed to send unhandled-exception alert");
                    }
                }

                if (context.Response.HasStarted) throw;
                // No Response.Clear(): it would drop the CORS headers already set upstream,
                // and the browser would report a CORS error instead of this message.
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new ErrorResponse("Something went wrong on our end. It's been logged."));
            }
        }

        public static bool ShouldAlert(DateTime nowUtc)
        {
            var last = Interlocked.Read(ref _lastAlertTicks);
            if (nowUtc.Ticks - last < AlertCooldown.Ticks) return false;
            return Interlocked.CompareExchange(ref _lastAlertTicks, nowUtc.Ticks, last) == last;
        }

        public static void ResetForTests() => Interlocked.Exchange(ref _lastAlertTicks, 0);

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}

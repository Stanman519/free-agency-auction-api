using System;
using System.IO;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Filters;
using FreeAgencyAuctionAPI.Repos;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Filters
{
    // Shares static cooldown state; keep these in one non-parallel collection.
    [Collection("UnhandledExceptionMiddleware")]
    public class UnhandledExceptionMiddlewareTests
    {
        private static DefaultHttpContext Ctx()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/confidence/picks";
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }

        [Fact]
        public async Task Throwing_Endpoint_Returns500Json_LogsAndAlerts()
        {
            UnhandledExceptionMiddleware.ResetForTests();
            var gm = new Mock<IGMBot>();
            var mw = new UnhandledExceptionMiddleware(_ => throw new InvalidOperationException("boom"),
                new Mock<ILogger<UnhandledExceptionMiddleware>>().Object);
            var ctx = Ctx();
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "https://fanpools.net";

            await mw.InvokeAsync(ctx, gm.Object);

            Assert.Equal(500, ctx.Response.StatusCode);
            Assert.Equal("https://fanpools.net", ctx.Response.Headers["Access-Control-Allow-Origin"]);
            ctx.Response.Body.Position = 0;
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            Assert.Contains("friendlyMessage", body);
            gm.Verify(g => g.NotifyMflError(It.Is<BotMessage>(m => m.Message.Contains("POST /confidence/picks") && m.Message.Contains("boom"))), Times.Once);
        }

        [Fact]
        public async Task AlertFailure_DoesNotMask_500()
        {
            UnhandledExceptionMiddleware.ResetForTests();
            var gm = new Mock<IGMBot>();
            gm.Setup(g => g.NotifyMflError(It.IsAny<BotMessage>())).ThrowsAsync(new Exception("groupme down"));
            var mw = new UnhandledExceptionMiddleware(_ => throw new Exception("boom"),
                new Mock<ILogger<UnhandledExceptionMiddleware>>().Object);
            var ctx = Ctx();

            await mw.InvokeAsync(ctx, gm.Object);

            Assert.Equal(500, ctx.Response.StatusCode);
        }

        [Fact]
        public void ShouldAlert_RateLimitsToOncePerCooldown()
        {
            UnhandledExceptionMiddleware.ResetForTests();
            var t0 = new DateTime(2027, 1, 10, 18, 0, 0, DateTimeKind.Utc);
            Assert.True(UnhandledExceptionMiddleware.ShouldAlert(t0));
            Assert.False(UnhandledExceptionMiddleware.ShouldAlert(t0.AddSeconds(30)));
            Assert.True(UnhandledExceptionMiddleware.ShouldAlert(t0.AddSeconds(61)));
        }

        [Fact]
        public async Task NoException_PassesThrough()
        {
            var gm = new Mock<IGMBot>();
            var mw = new UnhandledExceptionMiddleware(c => { c.Response.StatusCode = 204; return Task.CompletedTask; },
                new Mock<ILogger<UnhandledExceptionMiddleware>>().Object);
            var ctx = Ctx();
            await mw.InvokeAsync(ctx, gm.Object);
            Assert.Equal(204, ctx.Response.StatusCode);
            gm.VerifyNoOtherCalls();
        }
    }
}

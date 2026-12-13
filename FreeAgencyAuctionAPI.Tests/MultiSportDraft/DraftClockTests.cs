using System;
using System.Threading;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.MultiSportDraft;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    public class DraftClockSchedulerTests
    {
        private static readonly DateTime T0 = new(2027, 2, 15, 15, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void Idle_until_scheduled_then_keeps_earliest()
        {
            var s = new DraftClockScheduler();
            Assert.Null(s.Peek().Next);

            s.Schedule(T0.AddHours(2));
            s.Schedule(T0.AddHours(5)); // later: ignored
            Assert.Equal(T0.AddHours(2), s.Peek().Next);

            s.Schedule(T0.AddHours(1));
            Assert.Equal(T0.AddHours(1), s.Peek().Next);
        }

        [Fact]
        public void Earlier_deadline_wakes_waiter_later_one_does_not()
        {
            var s = new DraftClockScheduler();
            s.Schedule(T0.AddHours(2));
            var changed = s.Peek().Changed;

            s.Schedule(T0.AddHours(3));
            Assert.False(changed.IsCompleted);

            s.Schedule(T0.AddHours(1));
            Assert.True(changed.IsCompleted);
        }

        [Fact]
        public void Take_clears_and_schedule_during_scan_survives()
        {
            var s = new DraftClockScheduler();
            s.Schedule(T0);
            s.Take();
            Assert.Null(s.Peek().Next);

            s.Schedule(T0.AddHours(4)); // e.g. a manual pick lands mid-scan
            s.Schedule(T0.AddHours(6)); // scan re-schedules a later running clock
            Assert.Equal(T0.AddHours(4), s.Peek().Next);
        }

        [Fact]
        public void Local_kind_is_normalized_to_utc()
        {
            var s = new DraftClockScheduler();
            s.Schedule(DateTime.SpecifyKind(T0, DateTimeKind.Unspecified));
            Assert.Equal(DateTimeKind.Utc, s.Peek().Next!.Value.Kind);
            Assert.Equal(T0, s.Peek().Next);
        }
    }

    public class DraftClockBackgroundServiceTests
    {
        private static readonly DateTime Now = new(2027, 2, 15, 15, 0, 0, DateTimeKind.Utc);

        private sealed class Rig
        {
            public DraftClockScheduler Scheduler = new();
            public Mock<IMsdDraftService> Draft = new();
            public ServiceProvider Sp = null!;
            public DraftClockBackgroundService Svc = null!;
        }

        private static Rig Build(string dbName, Func<DateTime>? now = null, bool registerDb = true, params DraftContest[] contests)
        {
            var r = new Rig();
            var services = new ServiceCollection();
            if (registerDb) services.AddDbContext<AuctionContext>(o => o.UseInMemoryDatabase(dbName));
            services.AddScoped(_ => r.Draft.Object);
            r.Sp = services.BuildServiceProvider();
            if (registerDb)
            {
                using var scope = r.Sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                db.DraftContests.AddRange(contests);
                db.SaveChanges();
            }
            r.Svc = new DraftClockBackgroundService(r.Sp.GetRequiredService<IServiceScopeFactory>(), r.Scheduler,
                NullLogger<DraftClockBackgroundService>.Instance, now ?? (() => Now));
            return r;
        }

        private static DraftContest Contest(int poolId, string status, DateTime? expires) =>
            new() { PoolId = poolId, Status = status, ClockExpiresAt = expires, JoinCode = $"J{poolId}" };

        [Fact]
        public async Task Scan_autopicks_only_expired_and_schedules_next_running_clock()
        {
            var r = Build(nameof(Scan_autopicks_only_expired_and_schedules_next_running_clock), null, true,
                Contest(1, MsdConstants.Status.Drafting, Now.AddMinutes(-1)),
                Contest(2, MsdConstants.Status.Drafting, Now.AddHours(3)),
                Contest(3, MsdConstants.Status.Drafting, Now.AddHours(8)),
                Contest(4, MsdConstants.Status.Paused, null),
                Contest(5, MsdConstants.Status.Drafted, null));
            r.Draft.Setup(d => d.AutopickIfExpired(1, Now)).ReturnsAsync(true);

            await r.Svc.Scan(CancellationToken.None);

            r.Draft.Verify(d => d.AutopickIfExpired(1, Now), Times.Once);
            r.Draft.Verify(d => d.AutopickIfExpired(It.IsNotIn(1), It.IsAny<DateTime>()), Times.Never);
            Assert.Equal(Now.AddHours(3), r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Scan_with_no_running_drafts_goes_idle()
        {
            var r = Build(nameof(Scan_with_no_running_drafts_goes_idle), null, true,
                Contest(1, MsdConstants.Status.Setup, null));
            r.Scheduler.Schedule(Now);

            await r.Svc.Scan(CancellationToken.None);

            Assert.Null(r.Scheduler.Peek().Next); // no further DB queries until a draft write schedules one
        }

        [Fact]
        public async Task Autopick_that_does_nothing_retries_later()
        {
            var r = Build(nameof(Autopick_that_does_nothing_retries_later), null, true,
                Contest(1, MsdConstants.Status.Drafting, Now.AddMinutes(-1)));
            r.Draft.Setup(d => d.AutopickIfExpired(1, Now)).ReturnsAsync(false);

            await r.Svc.Scan(CancellationToken.None);

            Assert.Equal(Now + DraftClockBackgroundService.RetryAfterNoPick, r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Manual_pick_racing_the_scan_reschedules_its_real_deadline()
        {
            var name = nameof(Manual_pick_racing_the_scan_reschedules_its_real_deadline);
            var r = Build(name, null, true, Contest(1, MsdConstants.Status.Drafting, Now.AddMinutes(-1)));
            var newDeadline = Now.AddMinutes(5); // short clock, well under RetryAfterNoPick
            // the pick commits after the scan read the stale expiry; autopick then sees a running clock and does nothing
            r.Draft.Setup(d => d.AutopickIfExpired(1, Now)).Returns(async () =>
            {
                using var scope = r.Sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                (await db.DraftContests.FindAsync(1))!.ClockExpiresAt = newDeadline;
                await db.SaveChangesAsync();
                return false;
            });

            await r.Svc.Scan(CancellationToken.None);

            Assert.Equal(newDeadline, r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Autopick_on_finished_draft_goes_idle()
        {
            var r = Build(nameof(Autopick_on_finished_draft_goes_idle), null, true,
                Contest(1, MsdConstants.Status.Drafting, Now.AddMinutes(-1)));
            r.Draft.Setup(d => d.AutopickIfExpired(1, Now)).Returns(async () =>
            {
                using var scope = r.Sp.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                var c = (await db.DraftContests.FindAsync(1))!;
                c.Status = MsdConstants.Status.Drafted; c.ClockExpiresAt = null; // last pick made manually
                await db.SaveChangesAsync();
                return false;
            });

            await r.Svc.Scan(CancellationToken.None);

            Assert.Null(r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Autopick_throwing_retries_soon()
        {
            var r = Build(nameof(Autopick_throwing_retries_soon), null, true,
                Contest(1, MsdConstants.Status.Drafting, Now.AddMinutes(-1)));
            r.Draft.Setup(d => d.AutopickIfExpired(1, Now)).ThrowsAsync(new InvalidOperationException("boom"));

            await r.Svc.Scan(CancellationToken.None);

            Assert.Equal(Now + DraftClockBackgroundService.RetryAfterError, r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Db_failure_retries_soon()
        {
            var r = Build(nameof(Db_failure_retries_soon), null, registerDb: false);

            await r.Svc.Scan(CancellationToken.None);

            Assert.Equal(Now + DraftClockBackgroundService.RetryAfterError, r.Scheduler.Peek().Next);
        }

        [Fact]
        public async Task Running_service_scans_at_startup_and_wakes_on_new_deadline()
        {
            var fired = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var r = Build(nameof(Running_service_scans_at_startup_and_wakes_on_new_deadline), () => DateTime.UtcNow, true,
                Contest(1, MsdConstants.Status.Drafting, DateTime.UtcNow.AddMinutes(-1)),
                Contest(2, MsdConstants.Status.Drafting, DateTime.UtcNow.AddDays(1)));
            r.Draft.Setup(d => d.AutopickIfExpired(It.IsAny<int>(), It.IsAny<DateTime>()))
                .Callback<int, DateTime>((id, _) => fired.TrySetResult(id))
                .ReturnsAsync(true);

            await r.Svc.StartAsync(CancellationToken.None);
            try
            {
                // startup scan restores state after a restart: the already-expired pool 1 is autopicked
                Assert.Equal(1, await fired.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                // pool 2's clock is a day out; a draft write moving it to "now" must wake the sleeper
                fired = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var scope = r.Sp.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                    (await db.DraftContests.FindAsync(1))!.ClockExpiresAt = DateTime.UtcNow.AddDays(2);
                    (await db.DraftContests.FindAsync(2))!.ClockExpiresAt = DateTime.UtcNow.AddSeconds(-1);
                    await db.SaveChangesAsync();
                }
                r.Scheduler.Schedule(DateTime.UtcNow);
                Assert.Equal(2, await fired.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                await r.Svc.StopAsync(CancellationToken.None);
            }
        }
    }
}

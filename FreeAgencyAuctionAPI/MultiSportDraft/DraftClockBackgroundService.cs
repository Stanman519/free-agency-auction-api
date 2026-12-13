#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>
    /// In-memory "next pick deadline". Draft writes (start/pick/resume/undo) push their new deadline here;
    /// the clock service sleeps until the earliest one. No DB polling, so Neon can autosuspend when idle.
    /// Singleton; single API container (multi-instance would still be correct thanks to the row lock, just redundant).
    /// </summary>
    public interface IDraftClockScheduler
    {
        /// <summary>Wake no later than <paramref name="dueUtc"/>. Keeps the earliest of all scheduled times.</summary>
        void Schedule(DateTime dueUtc);
    }

    public sealed class DraftClockScheduler : IDraftClockScheduler
    {
        private readonly object _gate = new();
        private DateTime? _next;
        private TaskCompletionSource _changed = NewTcs();

        private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Schedule(DateTime dueUtc)
        {
            dueUtc = MsdDraftService.AsUtc(dueUtc);
            TaskCompletionSource? fire = null;
            lock (_gate)
            {
                if (_next != null && _next <= dueUtc) return;
                _next = dueUtc;
                fire = _changed;
                _changed = NewTcs();
            }
            fire.TrySetResult();
        }

        /// <summary>Earliest scheduled time (null = idle) and a task that completes when an earlier one arrives.</summary>
        public (DateTime? Next, Task Changed) Peek()
        {
            lock (_gate) return (_next, _changed.Task);
        }

        /// <summary>Clear before a DB scan; anything scheduled during the scan survives (it's re-set after Take).</summary>
        public void Take()
        {
            lock (_gate) _next = null;
        }
    }

    /// <summary>
    /// Autopicks when a pick clock expires. Sleeps until the scheduler's next deadline, then does one DB scan:
    /// autopicks due pools and re-schedules the earliest remaining deadline. One scan at startup restores the
    /// schedule after a restart. Each autopick takes the same row lock as a manual pick.
    /// </summary>
    public class DraftClockBackgroundService : BackgroundService
    {
        public static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan RetryAfterNoPick = TimeSpan.FromMinutes(15); // e.g. no legal pick; logged by the service
        private static readonly TimeSpan MaxSleep = TimeSpan.FromHours(12); // Task.Delay cap; waking early costs no query

        private readonly IServiceScopeFactory _scopes;
        private readonly DraftClockScheduler _scheduler;
        private readonly ILogger<DraftClockBackgroundService> _logger;
        private readonly Func<DateTime> _now;

        public DraftClockBackgroundService(IServiceScopeFactory scopes, DraftClockScheduler scheduler, ILogger<DraftClockBackgroundService> logger)
            : this(scopes, scheduler, logger, () => DateTime.UtcNow) { }

        public DraftClockBackgroundService(IServiceScopeFactory scopes, DraftClockScheduler scheduler, ILogger<DraftClockBackgroundService> logger, Func<DateTime> now)
        {
            _scopes = scopes;
            _scheduler = scheduler;
            _logger = logger;
            _now = now;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _scheduler.Schedule(_now()); // startup scan
            while (!stoppingToken.IsCancellationRequested)
            {
                var (next, changed) = _scheduler.Peek();
                if (next == null)
                {
                    await changed.WaitAsync(stoppingToken);
                    continue;
                }
                var wait = next.Value - _now();
                if (wait > TimeSpan.Zero)
                {
                    await Task.WhenAny(changed, Task.Delay(wait < MaxSleep ? wait : MaxSleep, stoppingToken));
                    continue;
                }
                await Scan(stoppingToken);
            }
        }

        /// <summary>One DB pass: autopick every expired pool, schedule the earliest still-running clock.</summary>
        public async Task Scan(CancellationToken ct)
        {
            _scheduler.Take();
            var now = _now();
            try
            {
                (int PoolId, DateTime Expires)[] clocks;
                using (var scope = _scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                    clocks = (await db.DraftContests
                            .Where(c => c.Status == MsdConstants.Status.Drafting && c.ClockExpiresAt != null)
                            .Select(c => new { c.PoolId, c.ClockExpiresAt })
                            .ToListAsync(ct))
                        .Select(c => (c.PoolId, MsdDraftService.AsUtc(c.ClockExpiresAt!.Value)))
                        .ToArray();
                }

                foreach (var (poolId, expires) in clocks)
                {
                    if (expires > now) { _scheduler.Schedule(expires); continue; }
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var svc = scope.ServiceProvider.GetRequiredService<IMsdDraftService>();
                        // the autopick restarts the clock, which schedules the next deadline itself
                        if (await svc.AutopickIfExpired(poolId, now))
                            _logger.LogInformation("Autopicked for pool {PoolId}", poolId);
                        else
                        {
                            // Usually a manual pick raced this scan: its Schedule() may have been cleared by Take(),
                            // so re-read the real deadline. Still expired = stuck (logged by the service): back off.
                            var db = scope.ServiceProvider.GetRequiredService<AuctionContext>();
                            var fresh = await db.DraftContests.AsNoTracking()
                                .Where(c => c.PoolId == poolId && c.Status == MsdConstants.Status.Drafting && c.ClockExpiresAt != null)
                                .Select(c => c.ClockExpiresAt).FirstOrDefaultAsync(ct);
                            var freshUtc = MsdDraftService.AsUtc(fresh);
                            if (freshUtc > now) _scheduler.Schedule(freshUtc.Value);
                            else if (freshUtc != null) _scheduler.Schedule(now + RetryAfterNoPick);
                        }
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "Autopick failed for pool {PoolId}", poolId);
                        _scheduler.Schedule(now + RetryAfterError);
                    }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(e, "Draft clock scan failed");
                _scheduler.Schedule(now + RetryAfterError);
            }
        }
    }
}

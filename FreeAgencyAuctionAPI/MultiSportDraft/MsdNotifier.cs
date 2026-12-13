#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Repos;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>
    /// Live draft room hub. Clients call JoinPool(poolId) and receive "DraftStateChanged" / "StandingsChanged"
    /// with { poolId }; they refetch state over HTTP. No auth (payloads carry no data).
    /// </summary>
    public class DraftHub : Microsoft.AspNetCore.SignalR.Hub
    {
        public static string Group(int poolId) => $"draft-{poolId}";

        public Task JoinPool(int poolId) => Groups.AddToGroupAsync(Context.ConnectionId, Group(poolId));
        public Task LeavePool(int poolId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(poolId));
    }

    public interface IMsdNotifier
    {
        Task DraftChanged(int poolId);
        Task StandingsChanged(IEnumerable<int> poolIds);
        Task GroupMe(string? botId, string message);
    }

    public class MsdNotifier : IMsdNotifier
    {
        private readonly IHubContext<DraftHub> _hub;
        private readonly IGMBot _bot;
        private readonly ILogger<MsdNotifier> _logger;

        public MsdNotifier(IHubContext<DraftHub> hub, IGMBot bot, ILogger<MsdNotifier> logger)
        {
            _hub = hub;
            _bot = bot;
            _logger = logger;
        }

        public async Task DraftChanged(int poolId)
        {
            try { await _hub.Clients.Group(DraftHub.Group(poolId)).SendAsync("DraftStateChanged", new { poolId }); }
            catch (Exception e) { _logger.LogWarning(e, "DraftStateChanged broadcast failed for pool {PoolId}", poolId); }
        }

        public async Task StandingsChanged(IEnumerable<int> poolIds)
        {
            foreach (var poolId in poolIds)
            {
                try { await _hub.Clients.Group(DraftHub.Group(poolId)).SendAsync("StandingsChanged", new { poolId }); }
                catch (Exception e) { _logger.LogWarning(e, "StandingsChanged broadcast failed for pool {PoolId}", poolId); }
            }
        }

        public async Task GroupMe(string? botId, string message)
        {
            if (string.IsNullOrWhiteSpace(botId)) return;
            try { await _bot.SendBotNotification(new BotMessage(message, botId)); }
            catch (Exception e) { _logger.LogWarning(e, "GroupMe post failed"); }
        }
    }
}

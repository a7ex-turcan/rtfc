using Microsoft.Extensions.Logging;
using Rtfc.Storage;

namespace Rtfc.Core;

/// <summary>
/// How much one subscription may push into a session in an hour (spec §10.4). The cap counts items, not pushes: a burst of new
/// tickets or chats cannot flood the session, while a chat that keeps going costs one item however many lines it gets. A
/// backstop counts every push, for one item that never stops changing. An item over the cap waits in the inbox, the status line
/// says so, and it goes in by itself once the hour has room.
/// </summary>
public sealed partial class Node
{
    /// <summary>Different items one subscription may push into a session per hour. Another push of an item already sent this hour does not count again.</summary>
    public const int SourceItemsPerHour = 20;

    /// <summary>Pushes of any item, later ones of the same item included, one subscription may make per hour.</summary>
    public const int SourcePushesPerHour = 120;

    private sealed record SourcePush(DateTimeOffset At, string ItemId);

    private readonly Lock _sourceCapLock = new();
    private readonly Dictionary<string, List<SourcePush>> _sourcePushes = new(StringComparer.Ordinal);

    /// <summary>Per subscription, the items over its cap, oldest first. Kept in memory: after a restart, a session that opens is offered what never went in.</summary>
    private readonly Dictionary<string, List<string>> _heldBack = new(StringComparer.Ordinal);

    /// <summary>Why the item may not go into a session now, or null when it may.</summary>
    private string? OverSourceCap(string subscriptionId, string itemId, DateTimeOffset now)
    {
        lock (_sourceCapLock)
        {
            var recent = RecentPushes(subscriptionId, now);
            if (recent.Count >= SourcePushesPerHour)
            {
                return $"Not sent into a session yet: this subscription already pushed {SourcePushesPerHour} times into your session this hour. It goes in by itself once the hour has room.";
            }

            if (!recent.Exists(p => p.ItemId == itemId) && recent.Select(p => p.ItemId).Distinct(StringComparer.Ordinal).Count() >= SourceItemsPerHour)
            {
                return $"Not sent into a session yet: this subscription already sent {SourceItemsPerHour} different items into your session this hour. It goes in by itself once the hour has room.";
            }

            return null;
        }
    }

    private void CountSourcePush(string subscriptionId, string itemId, DateTimeOffset now)
    {
        lock (_sourceCapLock)
        {
            RecentPushes(subscriptionId, now).Add(new SourcePush(now, itemId));
        }
    }

    /// <summary>Under the lock: the subscription's pushes of the last hour, the older ones dropped.</summary>
    private List<SourcePush> RecentPushes(string subscriptionId, DateTimeOffset now)
    {
        if (!_sourcePushes.TryGetValue(subscriptionId, out var pushes))
        {
            _sourcePushes[subscriptionId] = pushes = [];
        }

        pushes.RemoveAll(p => now - p.At > RateWindow);
        return pushes;
    }

    /// <summary>Records whether an item waits for the cap. True when that changed what the status line shows.</summary>
    private bool SetHeldBack(string subscriptionId, string itemId, bool held)
    {
        lock (_sourceCapLock)
        {
            if (held)
            {
                if (!_heldBack.TryGetValue(subscriptionId, out var items))
                {
                    _heldBack[subscriptionId] = items = [];
                }

                if (items.Contains(itemId, StringComparer.Ordinal))
                {
                    return false;
                }

                items.Add(itemId);
                return items.Count == 1;
            }

            if (!_heldBack.TryGetValue(subscriptionId, out var list) || !list.Remove(itemId))
            {
                return false;
            }

            if (list.Count > 0)
            {
                return false;
            }

            _heldBack.Remove(subscriptionId);
            return true;
        }
    }

    /// <summary>
    /// At the end of each tick of the source loop: what waited for the cap goes in, oldest first, as far as the hour has room now. An
    /// item handled meanwhile, or one whose subscription no longer pushes into a session, stops waiting.
    /// </summary>
    private void ReleaseHeldBack()
    {
        List<(string SubscriptionId, string[] Items)> waiting;
        lock (_sourceCapLock)
        {
            waiting = [.. _heldBack.Select(h => (h.Key, h.Value.ToArray()))];
        }

        if (waiting.Count == 0)
        {
            return;
        }

        var released = 0;
        var changed = false;
        lock (_deliverLock)
        {
            foreach (var (subscriptionId, items) in waiting)
            {
                var subscription = _db.GetSubscription(subscriptionId);
                foreach (var id in items)
                {
                    if (subscription is not { Mode: SourceMode.Session, Status: SubscriptionStatus.Active or SubscriptionStatus.Error }
                        || _db.GetMessage(id) is not { State: InboxState.Parked } item || !HasUnshownEvents(item))
                    {
                        changed |= SetHeldBack(subscriptionId, id, held: false);
                        continue;
                    }

                    if (!PushSourceItem(subscription, item))
                    {
                        break; // still over the cap: the rest wait their turn too
                    }

                    released++;
                }
            }
        }

        if (released > 0)
        {
            _logger.LogInformation("{Count} source item(s) that waited for the hourly cap went on", released);
        }

        if (released > 0 || changed)
        {
            WriteStatus();
            InboxChanged?.Invoke();
        }
    }

    /// <summary>Per project, the accounts of its subscriptions with items waiting for the cap: the status line's warning.</summary>
    private Dictionary<string, string[]> HeldBackSources()
    {
        string[] ids;
        lock (_sourceCapLock)
        {
            ids = [.. _heldBack.Keys];
        }

        return ids.Select(_db.GetSubscription).OfType<SubscriptionRow>()
            .GroupBy(s => s.ProjectId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(s => s.Account).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Whether a source item has events its sessions have not been shown: never shown at all, or newer than the newest it was shown with.</summary>
    private bool HasUnshownEvents(InboxMessage item) => _db.GetSeenEvent(item.Id) is null || UnseenEvents(item) > 0;
}

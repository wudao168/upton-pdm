using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

// Raw, versioned detail from a CommonEntity page. Membership always comes from the consumer's own query.
public sealed class U9PurchaseOrderReadShare(U9ProcurementSyncTuning tuning, TimeProvider clock)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Source> sources = new();
    private string? lastTrackingSource;

    internal Reader? Join(U9AuthenticationRequest authentication, bool collection)
    {
        var limit = Math.Clamp(tuning.SharedPurchaseOrderRows, 0, 50000);
        if (limit == 0 || tuning.SharedPurchaseOrderSeconds <= 0) return null;
        // Match the exact authenticated connection without retaining its credentials in the shared store.
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(authentication)));
        lock (gate)
        {
            if (!collection && lastTrackingSource != key)
            {
                if (lastTrackingSource is { } previous && sources.TryGetValue(previous, out var old) && old.IsIdle)
                    sources.Remove(previous);
                lastTrackingSource = key;
            }
            if (!sources.TryGetValue(key, out var source))
                sources.Add(key, source = new(limit, TimeSpan.FromSeconds(Math.Clamp(tuning.SharedPurchaseOrderSeconds, 1, 14400)), clock));
            source.TrimExpired();
            source.Join(collection);
            return new(this, key, source, collection, authentication.OrganizationCode);
        }
    }

    private void Leave(string key, Source source, bool collection)
    {
        lock (gate)
            if (source.Leave(collection) && key != lastTrackingSource) sources.Remove(key);
    }

    private bool CanHandOff(string key)
    {
        lock (gate) return key == lastTrackingSource;
    }

    internal sealed class Reader(U9PurchaseOrderReadShare owner, string key, Source source, bool collection, string organization) : IDisposable
    {
        private int disposed;
        public bool HasPeer => source.HasPeer(collection);
        public bool CanHandOff => collection && owner.CanHandOff(key);
        public string Organization => organization;
        public DateTimeOffset Now => source.Now;
        public bool Any(Func<JsonElement, bool> matches) => source.Any(collection, matches);
        public bool TryRead(string id, out JsonElement row) => source.TryRead(collection, id, out row);
        public void Remember(string id, JsonElement row, DateTimeOffset observedAt) => source.Remember(collection, id, row, observedAt);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Leave(key, source, collection);
        }
    }

    internal sealed class Source(int limit, TimeSpan validity, TimeProvider clock)
    {
        private sealed record Observation(string Id, JsonElement Row, bool Collection, DateTimeOffset ObservedAt);
        private readonly object gate = new();
        private readonly LinkedList<Observation> order = new();
        private readonly Dictionary<(string Id, bool Collection), LinkedListNode<Observation>> rows = new();
        private int trackingReaders;
        private int collectionReaders;
        public DateTimeOffset Now => clock.GetUtcNow();
        public bool IsIdle { get { lock (gate) return trackingReaders == 0 && collectionReaders == 0; } }

        public void Join(bool collection)
        {
            lock (gate)
                if (collection) collectionReaders++;
                else trackingReaders++;
        }

        public bool Leave(bool collection)
        {
            lock (gate)
            {
                if (collection) collectionReaders--;
                else trackingReaders--;
                return trackingReaders == 0 && collectionReaders == 0;
            }
        }

        public bool HasPeer(bool collection)
        {
            lock (gate) return collection ? trackingReaders > 0 : collectionReaders > 0;
        }

        public void TrimExpired()
        {
            var cutoff = Now - validity;
            lock (gate)
            {
                for (var node = order.First; node is not null;)
                {
                    var next = node.Next;
                    if (node.Value.ObservedAt < cutoff)
                    {
                        rows.Remove((node.Value.Id, node.Value.Collection));
                        order.Remove(node);
                    }
                    node = next;
                }
            }
        }

        public bool Any(bool collection, Func<JsonElement, bool> matches)
        {
            var cutoff = clock.GetUtcNow() - validity;
            lock (gate) return order.Any(row => row.Collection != collection && row.ObservedAt >= cutoff && matches(row.Row));
        }

        public bool TryRead(bool collection, string id, out JsonElement row)
        {
            var cutoff = clock.GetUtcNow() - validity;
            lock (gate)
            {
                if (rows.TryGetValue((id, !collection), out var result) && result.Value.ObservedAt >= cutoff)
                {
                    row = result.Value.Row;
                    return true;
                }
            }
            row = default;
            return false;
        }

        public void Remember(bool collection, string id, JsonElement row, DateTimeOffset observedAt)
        {
            lock (gate)
            {
                if (rows.TryGetValue((id, collection), out var node))
                {
                    if (node.Value.ObservedAt > observedAt) return;
                    order.Remove(node);
                }
                rows[(id, collection)] = order.AddLast(new Observation(id, row, collection, observedAt));
                if (rows.Count <= limit) return;
                var oldest = order.First!.Value;
                order.RemoveFirst();
                rows.Remove((oldest.Id, oldest.Collection));
            }
        }
    }
}

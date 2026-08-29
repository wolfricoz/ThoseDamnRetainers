using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ThoseDamnRetainers.Models;

namespace ThoseDamnRetainers.Services;

/// <summary>
/// Looks up what everyone else is asking, from universalis.app.
///
/// The game will not tell us the market price unless we ask it to go and look, item by item, so the
/// prices here come from a public aggregator instead. That data is uploaded by other players' clients
/// rather than read from the server, which means it can be stale — so every price carries the time it
/// was last reported, and the window shows it.
///
/// Your own retainers' listings are filtered out. Undercutting yourself in a loop is the obvious way
/// for a tool like this to quietly cost you money.
/// </summary>
public sealed class UniversalisClient : IDisposable
{
    private const string Endpoint = "https://universalis.app/api/v2";

    /// <summary>Universalis takes up to a hundred item ids per request.</summary>
    private const int BatchSize = 100;

    private readonly HttpClient http;
    private readonly CancellationTokenSource cancel = new();

    private readonly Dictionary<(uint ItemId, bool Hq), MarketPrice> cache = new();
    private readonly ConcurrentQueue<IReadOnlyList<MarketPrice>> arrivals = new();

    private int outstanding;

    public UniversalisClient()
    {
        http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        // Universalis asks callers to identify themselves.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ThoseDamnRetainers/0.1 (Dalamud plugin)");
    }

    public bool IsFetching => Volatile.Read(ref outstanding) > 0;

    public string LastError { get; private set; } = string.Empty;

    public DateTimeOffset? LastFetch { get; private set; }

    public MarketPrice? PriceOf(uint itemId, bool hq) =>
        cache.GetValueOrDefault((itemId, hq));

    public void Forget() => cache.Clear();

    /// <summary>Merges anything that has come back. Called from the framework tick, never off-thread.</summary>
    public void Tick()
    {
        while (arrivals.TryDequeue(out var batch))
        {
            foreach (var price in batch)
                cache[(price.ItemId, price.Hq)] = price;

            LastFetch = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Fetches prices for the given items. Both qualities are looked up in one go, since one request
    /// carries the listings for both.
    /// </summary>
    public void Fetch(IReadOnlyCollection<uint> itemIds, string scope, IReadOnlyCollection<string> ownRetainers)
    {
        if (itemIds.Count == 0) return;
        if (string.IsNullOrWhiteSpace(scope))
        {
            LastError = "Not logged in, so there is no world to compare against.";
            return;
        }

        LastError = string.Empty;

        var batches = itemIds.Distinct().Chunk(BatchSize).ToList();
        var mine = new HashSet<string>(ownRetainers, StringComparer.OrdinalIgnoreCase);

        foreach (var batch in batches)
        {
            Interlocked.Increment(ref outstanding);
            _ = FetchBatch(batch, scope, mine);
        }
    }

    private async Task FetchBatch(uint[] batch, string scope, HashSet<string> mine)
    {
        try
        {
            // A single id returns a bare item object rather than the keyed map, so always ask for
            // at least two and drop the filler.
            var ids = batch.Length == 1 ? $"{batch[0]},{batch[0]}" : string.Join(',', batch);
            var url = $"{Endpoint}/{Uri.EscapeDataString(scope)}/{ids}?listings=20&entries=0";

            using var response = await http.GetAsync(url, cancel.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancel.Token).ConfigureAwait(false);

            arrivals.Enqueue(Parse(document.RootElement, scope, mine));
        }
        catch (OperationCanceledException)
        {
            // Shutting down; nothing to report.
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Svc.Log.Warning(ex, "TDR: a Universalis lookup failed.");
        }
        finally
        {
            Interlocked.Decrement(ref outstanding);
        }
    }

    private static List<MarketPrice> Parse(JsonElement root, string scope, HashSet<string> mine)
    {
        var prices = new List<MarketPrice>();

        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in items.EnumerateObject())
                ReadItem(entry.Value, scope, mine, prices);
        }
        else
        {
            ReadItem(root, scope, mine, prices);
        }

        return prices;
    }

    private static void ReadItem(JsonElement item, string scope, HashSet<string> mine, List<MarketPrice> into)
    {
        if (!item.TryGetProperty("itemID", out var idElement)) return;
        if (!idElement.TryGetUInt32(out var itemId)) return;

        var updated = DateTimeOffset.UtcNow;
        if (item.TryGetProperty("lastUploadTime", out var uploaded) && uploaded.TryGetInt64(out var ms) && ms > 0)
            updated = DateTimeOffset.FromUnixTimeMilliseconds(ms);

        uint lowestNq = 0;
        uint lowestHq = 0;

        if (item.TryGetProperty("listings", out var listings) && listings.ValueKind == JsonValueKind.Array)
        {
            foreach (var listing in listings.EnumerateArray())
            {
                if (!listing.TryGetProperty("pricePerUnit", out var priceElement)) continue;
                if (!priceElement.TryGetUInt32(out var price) || price == 0) continue;

                // Skip our own: undercutting yourself is how a tool like this loses you money.
                if (listing.TryGetProperty("retainerName", out var retainer)
                    && retainer.GetString() is { Length: > 0 } name
                    && mine.Contains(name))
                    continue;

                var hq = listing.TryGetProperty("hq", out var hqElement)
                      && hqElement.ValueKind == JsonValueKind.True;

                if (hq)
                {
                    if (lowestHq == 0 || price < lowestHq) lowestHq = price;
                }
                else
                {
                    if (lowestNq == 0 || price < lowestNq) lowestNq = price;
                }
            }
        }

        into.Add(new MarketPrice(itemId, false, lowestNq, scope, updated));
        into.Add(new MarketPrice(itemId, true, lowestHq, scope, updated));
    }

    public void Dispose()
    {
        cancel.Cancel();
        cancel.Dispose();
        http.Dispose();
    }
}

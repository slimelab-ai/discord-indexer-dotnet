using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Linq;
using System.Collections.Concurrent;
using MongoDB.Bson;
using MongoDB.Driver;

namespace DiscordIndexer;

public class Program
{
    internal static readonly HttpClient Http = new();
    private const int DirectMessagesIntent = 1 << 12;
    private const int MessageContentIntent = 32768;
    private const int DefaultGatewayIntents = 37377; // GUILDS + GUILD_MESSAGES + DIRECT_MESSAGES + MESSAGE_CONTENT

    // Discord rate-limit coordination (header-driven). Key goal: avoid 429s by serializing per bucket.
    private static readonly DiscordRateLimiter RateLimiter = new();

    private static IMongoCollection<BsonDocument>? _messages;
    private static IMongoCollection<BsonDocument>? _backfill;
    private static IMongoCollection<BsonDocument>? _users;
    private static IMongoCollection<BsonDocument>? _channels;

    // In-memory channel cache: channel_id -> (guild_id, last_seen_ms)
    private static readonly ConcurrentDictionary<string, (string? guildId, long lastSeenMs)> ChannelCache = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> PendingMessageUpdates = new();
    private static TimeSpan _messageUpdateDebounce = TimeSpan.FromSeconds(10);
    private static int _startupReconcileLimit = 100;
    private static TimeSpan _startupReconcileWindow = TimeSpan.FromMinutes(15);
    private static string _apiBase = "https://discord.com/api/v10";

    private static int _backfillPageSize = 100; // Discord max
    private static int _backfillWorkers = 2;
    private static int _backfillRequestDelayMs = 500;
    private static TimeSpan _backfillClaimTimeout = BackfillState.DefaultClaimTimeout;
    private static TimeSpan _threadDiscoveryInterval = TimeSpan.FromMinutes(15);

    public static async Task Main(string[] args)
    {
        Console.WriteLine("Starting Discord Indexer (.NET)");

        var token = GetEnv("DISCORD_BOT_TOKEN");
        var apiBase = GetEnv("DISCORD_API_BASE", "https://discord.com/api/v10").TrimEnd('/');
        _apiBase = apiBase;
        var gatewayUrl = GetEnv("DISCORD_GATEWAY_URL", "wss://gateway.discord.gg/?v=10&encoding=json");
        var guildIdsCsv = GetEnv("DISCORD_GUILD_IDS", "");
        var dmBackfillEnabled = bool.Parse(GetEnv("INDEXER_DM_BACKFILL_ENABLED", "true"));
        var dmChannelIds = dmBackfillEnabled ? DmBackfill.ParseChannelIds(GetEnv("DISCORD_DM_CHANNEL_IDS", "")) : [];
        // Default intents:
        // - GUILDS (1)
        // - GUILD_MESSAGES (512)
        // - DIRECT_MESSAGES (4096)
        // - MESSAGE_CONTENT (32768)
        // NOTE: MESSAGE_CONTENT is privileged and must be enabled in the Discord Developer Portal.
        // Discord gates message content, embeds, attachments, and components together for many
        // gateway events; without it, image-only messages can index as blank messages with [] attachments.
        var intents = int.Parse(GetEnv("DISCORD_INTENTS", DefaultGatewayIntents.ToString()));
        if ((intents & MessageContentIntent) == 0)
        {
            Console.WriteLine("WARNING: DISCORD_INTENTS is missing MESSAGE_CONTENT (32768). Discord may omit content, embeds, attachments, and components from gateway events.");
        }

        var mongoUri = GetEnv("MONGODB_URI", "mongodb://localhost:27017");
        var mongoDbName = GetEnv("MONGODB_DB", "discord_index");

        _backfillPageSize = int.Parse(GetEnv("INDEXER_BACKFILL_PAGE_SIZE", _backfillPageSize.ToString()));
        _backfillWorkers = int.Parse(GetEnv("INDEXER_BACKFILL_WORKERS", _backfillWorkers.ToString()));
        _backfillRequestDelayMs = int.Parse(GetEnv("INDEXER_BACKFILL_REQUEST_DELAY_MS", _backfillRequestDelayMs.ToString()));
        var claimTimeoutMs = int.Parse(GetEnv("INDEXER_BACKFILL_CLAIM_TIMEOUT_MS", ((int)BackfillState.DefaultClaimTimeout.TotalMilliseconds).ToString()));
        _backfillClaimTimeout = TimeSpan.FromMilliseconds(Math.Max(1000, claimTimeoutMs));
        _messageUpdateDebounce = TimeSpan.FromMilliseconds(Math.Max(100, int.Parse(GetEnv("INDEXER_MESSAGE_UPDATE_DEBOUNCE_MS", "10000"))));
        _startupReconcileLimit = Math.Clamp(int.Parse(GetEnv("INDEXER_STARTUP_RECONCILE_LIMIT", "100")), 0, 1000);
        _startupReconcileWindow = TimeSpan.FromMinutes(Math.Max(1, int.Parse(GetEnv("INDEXER_STARTUP_RECONCILE_WINDOW_MINUTES", "15"))));
        _threadDiscoveryInterval = TimeSpan.FromMinutes(Math.Max(1, int.Parse(GetEnv("INDEXER_THREAD_DISCOVERY_INTERVAL_MINUTES", "15"))));

        if (_backfillPageSize is < 1 or > 100) _backfillPageSize = 100;

        // Mongo
        Console.WriteLine($"Connecting to MongoDB: {mongoUri}");
        var client = new MongoClient(mongoUri);
        var db = client.GetDatabase(mongoDbName);
        _messages = db.GetCollection<BsonDocument>("messages");
        _backfill = db.GetCollection<BsonDocument>("channel_backfill");
        _users = db.GetCollection<BsonDocument>("users");
        _channels = db.GetCollection<BsonDocument>("channels");
        await EnsureIndexes();
        Console.WriteLine("MongoDB indexes ensured.");

        // HTTP auth
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);

        // Recovery is startup-only, but must not delay gateway ingestion while the
        // bounded REST pass works through Discord's rate limits.
        _ = Task.Run(ReconcileRecentBotMessages);

        // Seed channels for backfill
        var guildIds = guildIdsCsv
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct()
            .ToArray();

        if (guildIds.Length == 0)
        {
            Console.WriteLine("DISCORD_GUILD_IDS not set; discovering guilds via Discord API...");
            guildIds = await ListGuildIds(apiBase);

            if (guildIds.Length == 0)
            {
                Console.WriteLine("WARN: No guilds returned from /users/@me/guilds. Guild backfill disabled.");
                Console.WriteLine("(Live gateway ingestion will still run.)");
            }
        }

        var verifiedDmIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        // Keep discovery away from the live gateway path, including when the bot has no guilds.
        var backfillDms = dmBackfillEnabled && (intents & DirectMessagesIntent) != 0;
        if (backfillDms)
            _ = Task.Run(() => DiscoverDmBackfills(apiBase, dmChannelIds, verifiedDmIds));

        if (guildIds.Length > 0 || backfillDms)
        {
            Console.WriteLine($"Starting backfill workers: {_backfillWorkers} (pageSize={_backfillPageSize})");
            for (var i = 0; i < _backfillWorkers; i++)
                _ = Task.Run(() => BackfillWorkerLoop(apiBase, verifiedDmIds));
        }

        if (guildIds.Length > 0)
        {
            // Archived enumeration can span many pages; never hold up the gateway.
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    foreach (var gid in guildIds)
                    {
                        try { await SeedGuildChannels(apiBase, gid); }
                        catch (Exception ex) { Console.WriteLine($"WARN: Discovery failed for guild {gid}: {ex.Message}"); }
                    }
                    await Task.Delay(_threadDiscoveryInterval);
                }
            });
        }

        // Live gateway ingestion
        Console.WriteLine("Starting Discord gateway live ingestion...");
        while (true)
        {
            try
            {
                await RunGatewayLoop(gatewayUrl, token, intents);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Gateway loop error: {ex.Message}");
            }

            await Task.Delay(5000);
        }
    }

    private static async Task EnsureIndexes()
    {
        if (_messages == null || _backfill == null || _users == null || _channels == null) return;

        await _messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("message_id"),
            new CreateIndexOptions { Unique = true }));

        await _messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("channel_id").Descending("timestamp_ms")));

        await _messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("author_id").Descending("timestamp_ms")));

        await _messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Descending("timestamp_ms")));

        await _messages.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("guild_id").Descending("timestamp_ms")));

        await _backfill.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("channel_id"),
            new CreateIndexOptions { Unique = true }));

        await _backfill.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("done").Ascending("updated_at")));

        await _users.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("user_id"),
            new CreateIndexOptions { Unique = true }));

        await _users.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Descending("last_seen_ms")));

        await _channels.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("channel_id"),
            new CreateIndexOptions { Unique = true }));

        await _channels.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("guild_id").Ascending("channel_id")));

        await _channels.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Descending("last_seen_ms")));
    }

    private static async Task<string[]> ListGuildIds(string apiBase)
    {
        // Uses GET /users/@me/guilds (Bot token)
        // Docs: https://discord.com/developers/docs/resources/user#get-current-user-guilds
        // This is paginated. We request up to 200 per page.

        var ids = new List<string>();
        string? after = null;

        while (true)
        {
            var url = $"{apiBase}/users/@me/guilds?limit=200";
            if (!string.IsNullOrEmpty(after)) url += $"&after={Uri.EscapeDataString(after)}";

            var resp = await RateLimiter.GetAsync(url, routeKey: "GET:/users/@me/guilds");
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"WARN: Failed to list guilds: {(int)resp.StatusCode} {resp.ReasonPhrase}");
                return ids.ToArray();
            }

            var json = await resp.Content.ReadAsStringAsync();
            var arr = JsonDocument.Parse(json).RootElement;
            if (arr.ValueKind != JsonValueKind.Array) break;

            var page = arr.EnumerateArray().ToArray();
            if (page.Length == 0) break;

            foreach (var g in page)
            {
                var id = g.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var name = g.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;

                if (!string.IsNullOrEmpty(id))
                {
                    ids.Add(id);
                    Console.WriteLine($"Discovered guild: {name ?? "(no-name)"} ({id})");
                    after = id;
                }
            }

            // If the API returns less than limit, we're done.
            if (page.Length < 200) break;
        }

        return ids.Distinct().ToArray();
    }

    private static async Task SeedGuildChannels(string apiBase, string guildId, bool discoverThreads = true)
    {
        if (_backfill == null) return;

        Console.WriteLine($"Fetching channels for guild {guildId}...");
        var url = $"{apiBase}/guilds/{guildId}/channels";
        using var resp = await RateLimiter.GetAsync(url, routeKey: "GET:/guilds/:guildId/channels");
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"WARN: Failed to list channels for guild {guildId}: {(int)resp.StatusCode} {resp.ReasonPhrase}");
            return;
        }

        var json = await resp.Content.ReadAsStringAsync();
        using var channelsDocument = JsonDocument.Parse(json);
        var arr = channelsDocument.RootElement;
        if (arr.ValueKind != JsonValueKind.Array) return;

        foreach (var ch in arr.EnumerateArray())
        {
            var type = ch.GetProperty("type").GetInt32();
            if (!ThreadDiscovery.IsThreadParent(type)) continue;

            var channelId = ch.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(channelId)) continue;

            // Keep a lookup of channel_id -> metadata (name/type/parent) for later analysis.
            // This also helps fill guild_id when Discord message payloads omit it.
            await UpsertChannelFromGuildList(ch, guildId);

            // Forum/media messages live in child threads, not the parent channel.
            if (type is 0 or 5) await SeedBackfillChannel(channelId!, guildId);
        }
        if (!discoverThreads) return;
        var discovery = new ThreadDiscovery(RateLimiter.GetAsync, SeedThread, Console.WriteLine);
        await discovery.DiscoverGuild(apiBase, guildId, arr.EnumerateArray().ToArray());
    }

    private static async Task DiscoverDmBackfills(
        string apiBase, string[] explicitIds, ConcurrentDictionary<string, byte> verifiedDmIds)
    {
        if (_channels == null) return;
        var lastAttempt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        while (true)
        {
            try
            {
                // TouchChannel already remembers channels seen by live ingestion. Missing guild_id
                // is only a candidate, not evidence that this is an accessible, one-to-one DM.
                var candidates = explicitIds.Length > 0
                    ? explicitIds
                    : (await _channels.DistinctAsync<string>("channel_id",
                        Builders<BsonDocument>.Filter.Eq("guild_id", BsonNull.Value))).ToList().ToArray();
                foreach (var id in candidates)
                {
                    if (!DmBackfill.IsChannelId(id) || verifiedDmIds.ContainsKey(id)) continue;
                    var now = DateTimeOffset.UtcNow;
                    if (lastAttempt.TryGetValue(id, out var triedAt) && now - triedAt < TimeSpan.FromMinutes(5))
                        continue;

                    lastAttempt[id] = now;
                    if (!await VerifyDmChannel(apiBase, id)) continue;
                    await SeedBackfillChannel(id, guildId: null);
                    verifiedDmIds.TryAdd(id, 0);
                    lastAttempt.Remove(id);
                    await Task.Delay(Math.Max(0, _backfillRequestDelayMs));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"WARN: DM backfill discovery could not complete: {ex.GetType().Name}.");
            }

            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<bool> VerifyDmChannel(string apiBase, string channelId)
    {
        try
        {
            using var resp = await RateLimiter.GetAsync($"{apiBase}/channels/{channelId}", routeKey: "GET:/channels/:channelId");
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"WARN: Cannot verify DM backfill channel {channelId}: {(int)resp.StatusCode}. Skipping.");
                return false;
            }

            using var document = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (DmBackfill.IsDirectMessageChannel(document.RootElement, channelId)) return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Console.WriteLine($"WARN: Cannot verify DM backfill channel {channelId}: {ex.GetType().Name}. Skipping.");
            return false;
        }

        Console.WriteLine($"WARN: DM backfill channel {channelId} is not a matching one-to-one DM. Skipping.");
        return false;
    }

    private static async Task SeedThread(JsonElement thread, string guildId)
    {
        await UpsertChannelFromGuildList(thread, guildId);
        var id = thread.GetProperty("id").GetString();
        if (id != null) await SeedBackfillChannel(id, guildId,
            thread.TryGetProperty("last_message_id", out var last) && last.ValueKind == JsonValueKind.String ? last.GetString() : null);
    }

    private static async Task SeedBackfillChannel(string channelId, string? guildId, string? threadHead = null)
    {
        if (_backfill == null) return;

        var filter = Builders<BsonDocument>.Filter.Eq("channel_id", channelId);
        var existing = await _backfill.Find(filter).FirstOrDefaultAsync();
        if (existing != null)
        {
            // Preserve unfinished cursors across repeated discovery and crashes. A completed
            // thread with a changed head gets a bounded catch-up pass from newest to prior head.
            if (ThreadBackfillState.NeedsCatchup(existing, threadHead))
            {
                var priorHead = existing.GetValue("head_message_id", BsonNull.Value);
                var update = Builders<BsonDocument>.Update.Set("done", false).Set("claimed", false)
                    .Set("cursor_before", BsonNull.Value).Set("stop_at_message_id", priorHead)
                    .Set("head_message_id", threadHead).Set("access_blocked", false).Set("updated_at", DateTime.UtcNow);
                // A forbidden first attempt never indexed the old head, so retry full history.
                if (existing.GetValue("access_blocked", false).AsBoolean)
                    update = update.Set("stop_at_message_id", BsonNull.Value);
                await _backfill.UpdateOneAsync(filter & Builders<BsonDocument>.Filter.Eq("done", true), update);
            }
            return;
        }

        var doc = new BsonDocument
        {
            { "channel_id", channelId },
            { "guild_id", guildId == null ? (BsonValue)BsonNull.Value : new BsonString(guildId) },
            { "cursor_before", BsonNull.Value },
            { "done", false },
            { "claimed", false },
            { "created_at", DateTime.UtcNow },
            { "updated_at", DateTime.UtcNow },
            { "error_count", 0 },
            { "head_message_id", threadHead == null ? (BsonValue)BsonNull.Value : new BsonString(threadHead) },
        };

        try
        {
            await _backfill.InsertOneAsync(doc);
            Console.WriteLine($"Seeded backfill for channel {channelId}");
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Another worker seeded the same channel.
        }
    }

    private static async Task BackfillWorkerLoop(string apiBase, ConcurrentDictionary<string, byte> verifiedDmIds)
    {
        if (_backfill == null) return;

        while (true)
        {
            try
            {
                var claim = await ClaimNextChannel(verifiedDmIds.Keys);
                if (claim == null)
                {
                    await Task.Delay(2000);
                    continue;
                }

                var channelId = claim["channel_id"].AsString;
                var cursor = claim.Contains("cursor_before") && !claim["cursor_before"].IsBsonNull
                    ? claim["cursor_before"].AsString
                    : null;

                var stopAt = claim.GetValue("stop_at_message_id", BsonNull.Value);
                var (newCursor, done, count, errorDelta, retryAfterMs) = await BackfillOnePage(apiBase, channelId, cursor,
                    stopAt.IsString ? stopAt.AsString : null);

                await UpdateChannelState(channelId, newCursor, done, errorDelta);

                // Throttle: honor Retry-After/rate limit headers when present, otherwise use a small steady delay.
                var delay = retryAfterMs > 0 ? retryAfterMs : _backfillRequestDelayMs;
                if (delay < 0) delay = 0;
                await Task.Delay(delay);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Backfill worker error: {ex.Message}");
                await Task.Delay(2000);
            }
        }
    }

    private static async Task<BsonDocument?> ClaimNextChannel(ICollection<string> verifiedDmIds)
    {
        if (_backfill == null) return null;

        var staleCutoff = DateTime.UtcNow.Subtract(_backfillClaimTimeout);
        // Persisted DM jobs must never resume when their channel is removed from the opt-in list.
        var scope = Builders<BsonDocument>.Filter.Type("guild_id", BsonType.String);
        if (verifiedDmIds.Count > 0)
            scope |= Builders<BsonDocument>.Filter.Eq("guild_id", BsonNull.Value)
                & Builders<BsonDocument>.Filter.In("channel_id", verifiedDmIds);

        var filter = Builders<BsonDocument>.Filter.And(
            scope,
            Builders<BsonDocument>.Filter.Eq("done", false),
            Builders<BsonDocument>.Filter.Or(
                Builders<BsonDocument>.Filter.Ne("claimed", true),
                Builders<BsonDocument>.Filter.Lt("updated_at", staleCutoff)
            )
        );

        var update = Builders<BsonDocument>.Update
            .Set("claimed", true)
            .Set("updated_at", DateTime.UtcNow);

        return await _backfill.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<BsonDocument>
            {
                ReturnDocument = ReturnDocument.After,
                Sort = Builders<BsonDocument>.Sort.Ascending("updated_at")
            });
    }

    private static async Task UpdateChannelState(string channelId, string? newCursor, bool done, int errorDelta)
    {
        if (_backfill == null) return;

        var filter = Builders<BsonDocument>.Filter.Eq("channel_id", channelId);

        var cursorVal = newCursor == null ? (BsonValue)BsonNull.Value : new BsonString(newCursor);

        var upd = Builders<BsonDocument>.Update
            .Set<BsonValue>("cursor_before", cursorVal)
            .Set("done", done)
            .Set("claimed", false)
            .Set("access_blocked", done && errorDelta > 0)
            .Set("updated_at", DateTime.UtcNow);

        if (errorDelta > 0)
            upd = upd.Inc("error_count", errorDelta);

        await _backfill.UpdateOneAsync(filter, upd);
    }

    private static async Task<(string? newCursor, bool done, int count, int errorDelta, int retryAfterMs)> BackfillOnePage(string apiBase, string channelId, string? before, string? stopAt = null)
    {
        var url = $"{apiBase}/channels/{channelId}/messages?limit={_backfillPageSize}";
        if (!string.IsNullOrEmpty(before))
            url += $"&before={before}";

        using var resp = await RateLimiter.GetAsync(url, routeKey: "GET:/channels/:channelId/messages");

        // Rate limiting
        if ((int)resp.StatusCode == 429)
        {
            // Discord usually returns Retry-After in seconds (as header), sometimes also in JSON body.
            var retry = resp.Headers.RetryAfter?.Delta;
            var retryMs = retry != null ? (int)Math.Ceiling(retry.Value.TotalMilliseconds) : 2000;

            // Try parsing JSON body retry_after (seconds)
            try
            {
                var body = await resp.Content.ReadAsStringAsync();
                var root429 = JsonDocument.Parse(body).RootElement;
                if (root429.TryGetProperty("retry_after", out var ra) && ra.TryGetDouble(out var secs))
                {
                    retryMs = (int)Math.Ceiling(secs * 1000);
                }
            }
            catch
            {
                // ignore
            }

            if (retryMs < 250) retryMs = 250;
            Console.WriteLine($"WARN: Backfill rate-limited for channel {channelId}: 429. Sleeping {retryMs}ms then retrying.");
            return (before, false, 0, 1, retryMs);
        }

        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                Console.WriteLine($"WARN: Backfill cannot read channel {channelId}: {(int)resp.StatusCode} {resp.ReasonPhrase}. Marking done.");
                return (before, true, 0, 1, _backfillRequestDelayMs);
            }

            Console.WriteLine($"WARN: Backfill fetch failed for channel {channelId}: {(int)resp.StatusCode} {resp.ReasonPhrase}");
            return (before, false, 0, 1, _backfillRequestDelayMs);
        }

        // If we are about to hit the limit, honor reset-after headers.
        // Discord headers: X-RateLimit-Remaining, X-RateLimit-Reset-After (seconds)
        var preDelayMs = 0;
        try
        {
            if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remVals))
            {
                var remStr = remVals.FirstOrDefault();
                if (int.TryParse(remStr, out var remaining) && remaining <= 0)
                {
                    if (resp.Headers.TryGetValues("X-RateLimit-Reset-After", out var resetVals))
                    {
                        var resetStr = resetVals.FirstOrDefault();
                        if (double.TryParse(resetStr, out var resetAfterSecs))
                        {
                            preDelayMs = (int)Math.Ceiling(resetAfterSecs * 1000);
                        }
                    }
                }
            }
        }
        catch
        {
            // ignore header parse issues
        }

        var json = await resp.Content.ReadAsStringAsync();
        using var messagesDocument = JsonDocument.Parse(json);
        var root = messagesDocument.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            return (before, false, 0, 1, preDelayMs);

        var msgs = root.EnumerateArray().ToList();
        var messageIds = msgs
            .Select(m => m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToArray();
        var pageResult = ThreadBackfillState.ApplyPage(before, messageIds, stopAt);

        if (msgs.Count == 0)
        {
            Console.WriteLine($"Backfill done for channel {channelId}");
            return (pageResult.NewCursor, true, 0, 0, preDelayMs);
        }

        foreach (var m in msgs)
        {
            if (stopAt != null && !ThreadBackfillState.IsAfter(m.GetProperty("id").GetString()!, stopAt)) continue;
            await InsertMessage(m, source: "backfill");
        }

        Console.WriteLine($"Backfilled {msgs.Count} messages from channel {channelId}");
        return (pageResult.NewCursor, pageResult.Done, msgs.Count, 0, preDelayMs);
    }

    private static async Task InsertMessage(JsonElement msg, string source)
    {
        if (_messages == null) return;

        var id = msg.GetProperty("id").GetString() ?? "";
        var channelId = msg.TryGetProperty("channel_id", out var cid) ? cid.GetString() : null;
        var timestamp = msg.TryGetProperty("timestamp", out var ts) ? ts.GetString() : null;
        var guildId = msg.TryGetProperty("guild_id", out var gid) ? gid.GetString() : null;

        string? authorId = null;
        string? authorUsername = null;
        string? authorGlobalName = null;
        if (msg.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
        {
            authorId = author.TryGetProperty("id", out var aid) ? aid.GetString() : null;
            authorUsername = author.TryGetProperty("username", out var au) ? au.GetString() : null;
            authorGlobalName = author.TryGetProperty("global_name", out var agn) ? agn.GetString() : null;
        }

        long tsMs = 0;
        if (!string.IsNullOrEmpty(timestamp) && DateTimeOffset.TryParse(timestamp, out var dto))
            tsMs = dto.ToUnixTimeMilliseconds();

        // Discord REST backfill payloads often omit guild_id. Fill it from the channels/backfill collections.
        if (string.IsNullOrEmpty(guildId) && !string.IsNullOrEmpty(channelId))
        {
            guildId = await GetGuildIdForChannel(channelId!);
        }

        // Touch channel lookup (helps map channel_id -> guild_id/name over time)
        if (!string.IsNullOrEmpty(channelId))
        {
            await TouchChannel(channelId!, guildId, tsMs);
        }

        var attachments = ExtractAttachments(msg);
        var doc = new BsonDocument
        {
            { "message_id", id },
            { "channel_id", channelId == null ? (BsonValue)BsonNull.Value : new BsonString(channelId) },
            { "guild_id", guildId == null ? (BsonValue)BsonNull.Value : new BsonString(guildId) },
            { "author_id", authorId == null ? (BsonValue)BsonNull.Value : new BsonString(authorId) },
            { "timestamp", timestamp == null ? (BsonValue)BsonNull.Value : new BsonString(timestamp) },
            { "timestamp_ms", tsMs },
            { "source", source },
            { "attachments", attachments },
            { "attachment_count", attachments.Count },
            { "has_attachments", attachments.Count > 0 },
            { "raw", BsonDocument.Parse(msg.GetRawText()) },
            { "ingested_at", DateTime.UtcNow },
        };

        try
        {
            await _messages.InsertOneAsync(doc);
        }
        catch (MongoWriteException mwx) when (mwx.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            await RefreshDuplicateMessage(id, msg);
        }

        // Maintain a small user lookup table for ID -> latest name (helps profiling by user_id)
        if (_users != null && !string.IsNullOrEmpty(authorId))
        {
            var uf = Builders<BsonDocument>.Filter.Eq("user_id", authorId);
            var uu = Builders<BsonDocument>.Update
                .Set("user_id", authorId)
                .Set("username", authorUsername == null ? (BsonValue)BsonNull.Value : new BsonString(authorUsername))
                .Set("global_name", authorGlobalName == null ? (BsonValue)BsonNull.Value : new BsonString(authorGlobalName))
                .Set("last_seen_ms", tsMs)
                .Set("updated_at", DateTime.UtcNow);

            try
            {
                await _users.UpdateOneAsync(uf, uu, new UpdateOptions { IsUpsert = true });
            }
            catch
            {
                // ignore lookup races/errors
            }
        }
    }

    private static void QueueMessageUpdate(JsonElement msg)
    {
        if (!msg.TryGetProperty("id", out var idElement)) return;
        var messageId = idElement.GetString();
        if (string.IsNullOrEmpty(messageId)) return;
        var channelId = msg.TryGetProperty("channel_id", out var channelIdElement)
            ? channelIdElement.GetString()
            : null;

        var replacement = new CancellationTokenSource();
        PendingMessageUpdates.AddOrUpdate(messageId!, replacement, (_, previous) =>
        {
            previous.Cancel();
            previous.Dispose();
            return replacement;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_messageUpdateDebounce, replacement.Token);
                if (!PendingMessageUpdates.TryGetValue(messageId!, out var current) || current != replacement) return;
                await RefreshMessageFromDiscord(messageId!, channelId);
                PendingMessageUpdates.TryRemove(new KeyValuePair<string, CancellationTokenSource>(messageId!, replacement));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"WARN: Failed to settle message update {messageId}: {ex.Message}");
                PendingMessageUpdates.TryRemove(new KeyValuePair<string, CancellationTokenSource>(messageId!, replacement));
            }
            finally
            {
                replacement.Dispose();
            }
        });
    }

    private static async Task RefreshMessageFromDiscord(string messageId, string? channelId)
    {
        if (_messages == null || string.IsNullOrEmpty(channelId)) return;
        var url = $"{_apiBase}/channels/{channelId}/messages/{messageId}";
        using var response = await RateLimiter.GetAsync(url, routeKey: "GET:/channels/:channelId/messages/:messageId");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await DeleteMessage(messageId);
            return;
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Discord returned {(int)response.StatusCode} {response.ReasonPhrase}");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await UpdateMessage(document.RootElement);
    }

    private static async Task UpdateMessage(JsonElement msg)
    {
        if (_messages == null) return;
        var messageId = msg.GetProperty("id").GetString();
        if (string.IsNullOrEmpty(messageId)) return;
        var attachments = ExtractAttachments(msg);
        var update = Builders<BsonDocument>.Update
            .Set("raw", BsonDocument.Parse(msg.GetRawText()))
            .Set("attachments", attachments)
            .Set("attachment_count", attachments.Count)
            .Set("has_attachments", attachments.Count > 0)
            .Set("edited_at", DateTime.UtcNow);
        await _messages.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("message_id", messageId), update);
    }

    private static async Task DeleteMessage(string messageId)
    {
        if (PendingMessageUpdates.TryRemove(messageId, out var pending))
        {
            pending.Cancel();
            pending.Dispose();
        }
        if (_messages != null)
            await _messages.DeleteOneAsync(Builders<BsonDocument>.Filter.Eq("message_id", messageId));
    }

    private static async Task ReconcileRecentBotMessages()
    {
        if (_messages == null || _startupReconcileLimit == 0) return;
        try
        {
            var cutoff = DateTimeOffset.UtcNow.Subtract(_startupReconcileWindow).ToUnixTimeMilliseconds();
            var filter = Builders<BsonDocument>.Filter.Eq("raw.author.bot", true) &
                         Builders<BsonDocument>.Filter.Gte("timestamp_ms", cutoff);
            var candidates = await _messages.Find(filter)
                .Sort(Builders<BsonDocument>.Sort.Descending("timestamp_ms"))
                .Limit(_startupReconcileLimit)
                .Project(Builders<BsonDocument>.Projection.Include("message_id").Include("channel_id"))
                .ToListAsync();

            foreach (var candidate in candidates)
            {
                if (!candidate.TryGetValue("message_id", out var mid) || !mid.IsString ||
                    !candidate.TryGetValue("channel_id", out var cid) || !cid.IsString) continue;
                try { await RefreshMessageFromDiscord(mid.AsString, cid.AsString); }
                catch (Exception ex) { Console.WriteLine($"WARN: Startup reconciliation failed for {mid.AsString}: {ex.Message}"); }
            }
            if (candidates.Count > 0)
                Console.WriteLine($"Startup reconciliation checked {candidates.Count} recent bot messages.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WARN: Startup reconciliation skipped: {ex.Message}");
        }
    }

    internal static BsonArray ExtractAttachments(JsonElement msg)
    {
        var attachments = new BsonArray();
        if (!msg.TryGetProperty("attachments", out var rawAttachments) || rawAttachments.ValueKind != JsonValueKind.Array)
            return attachments;

        foreach (var attachment in rawAttachments.EnumerateArray())
        {
            if (attachment.ValueKind != JsonValueKind.Object)
                continue;

            var doc = new BsonDocument
            {
                { "id", ReadString(attachment, "id") },
                { "filename", ReadString(attachment, "filename") },
                { "content_type", ReadString(attachment, "content_type") },
                { "size", ReadInt64(attachment, "size") },
                { "width", ReadNullableInt32(attachment, "width") },
                { "height", ReadNullableInt32(attachment, "height") },
                { "url", ReadString(attachment, "url") },
                { "proxy_url", ReadString(attachment, "proxy_url") },
            };

            if (attachment.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind is JsonValueKind.True or JsonValueKind.False)
                doc.Add("ephemeral", ephemeral.GetBoolean());

            if (attachment.TryGetProperty("flags", out var flags) && flags.TryGetInt32(out var flagValue))
                doc.Add("flags", flagValue);

            attachments.Add(doc);
        }

        return attachments;
    }

    private static async Task RefreshDuplicateMessage(string messageId, JsonElement msg)
    {
        if (_messages == null || string.IsNullOrEmpty(messageId)) return;

        var attachments = ExtractAttachments(msg);
        var update = Builders<BsonDocument>.Update
            .Set("raw", BsonDocument.Parse(msg.GetRawText()))
            .Set("attachments", attachments)
            .Set("attachment_count", attachments.Count)
            .Set("has_attachments", attachments.Count > 0);

        // Let persistence failures keep the backfill cursor on this page for retry.
        await _messages.UpdateOneAsync(MessageRevision.RefreshFilter(messageId, msg), update);
    }

    private static BsonValue ReadString(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? new BsonString(value.GetString() ?? "")
            : BsonNull.Value;
    }

    private static BsonValue ReadInt64(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed)
            ? new BsonInt64(parsed)
            : BsonNull.Value;
    }

    private static BsonValue ReadNullableInt32(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed)
            ? new BsonInt32(parsed)
            : BsonNull.Value;
    }


    private static async Task UpsertChannelFromGuildList(JsonElement ch, string guildId)
    {
        if (_channels == null) return;

        var channelId = ch.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrEmpty(channelId)) return;

        var type = ch.TryGetProperty("type", out var tEl) && tEl.TryGetInt32(out var tv) ? tv : (int?)null;
        var name = ch.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
        var parentId = ch.TryGetProperty("parent_id", out var pEl) ? pEl.GetString() : null;
        var nsfw = ch.TryGetProperty("nsfw", out var nsEl) && nsEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? nsEl.GetBoolean()
            : (bool?)null;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var f = Builders<BsonDocument>.Filter.Eq("channel_id", channelId);
        var u = Builders<BsonDocument>.Update
            .Set("channel_id", channelId)
            .Set("guild_id", guildId)
            .Set("type", type == null ? (BsonValue)BsonNull.Value : new BsonInt32(type.Value))
            .Set("name", name == null ? (BsonValue)BsonNull.Value : new BsonString(name))
            .Set("parent_id", parentId == null ? (BsonValue)BsonNull.Value : new BsonString(parentId))
            .Set("nsfw", nsfw == null ? (BsonValue)BsonNull.Value : new BsonBoolean(nsfw.Value))
            .Max("last_seen_ms", nowMs)
            .Set("updated_at", DateTime.UtcNow);
        if (ch.TryGetProperty("thread_metadata", out var threadMetadata))
            u = u.Set("thread_metadata", BsonDocument.Parse(threadMetadata.GetRawText()));

        try
        {
            await _channels.UpdateOneAsync(f, u, new UpdateOptions { IsUpsert = true });
            ChannelCache[channelId] = (guildId, nowMs);
        }
        catch
        {
            // ignore
        }
    }

    private static async Task TouchChannel(string channelId, string? guildId, long tsMs)
    {
        if (_channels == null) return;

        // Use in-memory cache as a cheap guard.
        if (ChannelCache.TryGetValue(channelId, out var existing) && existing.lastSeenMs >= tsMs && (guildId == null || existing.guildId == guildId))
            return;

        var f = Builders<BsonDocument>.Filter.Eq("channel_id", channelId);
        var u = Builders<BsonDocument>.Update
            .Set("channel_id", channelId)
            .Set("guild_id", guildId == null ? (BsonValue)BsonNull.Value : new BsonString(guildId))
            .Max("last_seen_ms", tsMs)
            .Set("updated_at", DateTime.UtcNow);

        try
        {
            await _channels.UpdateOneAsync(f, u, new UpdateOptions { IsUpsert = true });
            ChannelCache[channelId] = (guildId, tsMs);
        }
        catch
        {
            // ignore
        }
    }

    private static async Task<string?> GetGuildIdForChannel(string channelId)
    {
        // Fast path: in-memory cache
        if (ChannelCache.TryGetValue(channelId, out var cached) && !string.IsNullOrEmpty(cached.guildId))
            return cached.guildId;

        // Mongo lookup: channels collection
        if (_channels != null)
        {
            try
            {
                var doc = await _channels.Find(Builders<BsonDocument>.Filter.Eq("channel_id", channelId)).FirstOrDefaultAsync();
                if (doc != null && doc.TryGetValue("guild_id", out var gidVal) && gidVal.IsString)
                {
                    var gid = gidVal.AsString;
                    ChannelCache[channelId] = (gid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    return gid;
                }
            }
            catch
            {
                // ignore
            }
        }

        // Fallback: backfill state has guild_id for seeded channels
        if (_backfill != null)
        {
            try
            {
                var bf = await _backfill.Find(Builders<BsonDocument>.Filter.Eq("channel_id", channelId)).FirstOrDefaultAsync();
                if (bf != null && bf.TryGetValue("guild_id", out var bg) && bg.IsString)
                {
                    var gid = bg.AsString;
                    ChannelCache[channelId] = (gid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    return gid;
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

    private static readonly ConcurrentDictionary<string, byte> PendingGuildRefreshes = new();
    private static void QueueGuildRefresh(string guildId)
    {
        if (!PendingGuildRefreshes.TryAdd(guildId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // Coalesce role/category bursts and keep REST work off the gateway reader.
                await Task.Delay(1000);
                await SeedGuildChannels(_apiBase, guildId, discoverThreads: false);
            }
            catch (Exception ex) { Console.WriteLine($"WARN: Channel refresh failed for guild {guildId}: {ex.GetType().Name}"); }
            finally { PendingGuildRefreshes.TryRemove(guildId, out _); }
        });
    }
    private static async Task RunGatewayLoop(string gatewayUrl, string token, int intents)
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(gatewayUrl), CancellationToken.None);

        using var helloDoc = await ReceiveJson(ws);
        var interval = helloDoc.RootElement.GetProperty("d").GetProperty("heartbeat_interval").GetInt32();

        int? seq = null;

        using var cts = new CancellationTokenSource();

        var hbTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(interval);
                var payload = new { op = 1, d = seq };
                await SendJson(ws, payload);
            }
        });

        var identify = new
        {
            op = 2,
            d = new
            {
                token,
                intents,
                properties = new { os = "linux", browser = "discord-indexer", device = "discord-indexer" }
            }
        };
        await SendJson(ws, identify);

        while (ws.State == WebSocketState.Open)
        {
            using var msg = await ReceiveJson(ws);
            var root = msg.RootElement;

            if (root.TryGetProperty("s", out var sEl) && sEl.ValueKind != JsonValueKind.Null)
                seq = sEl.GetInt32();

            var op = root.GetProperty("op").GetInt32();
            if (op == 0)
            {
                var t = root.GetProperty("t").GetString();
                var d = root.GetProperty("d");

                var refreshGuild = ChannelDiscovery.GuildNeedingRefresh(t, d);
                if (refreshGuild != null) QueueGuildRefresh(refreshGuild);

                if (t == "MESSAGE_CREATE")
                {
                    await InsertMessage(d, source: "live");
                }
                else if (t is "CHANNEL_CREATE" or "CHANNEL_UPDATE")
                {
                    await ChannelDiscovery.HandleGatewayEvent(t, d, UpsertChannelFromGuildList,
                        (channelId, guildId) => SeedBackfillChannel(channelId, guildId));
                }
                else if (t is "THREAD_CREATE" or "THREAD_UPDATE")
                {
                    if (d.TryGetProperty("guild_id", out var guild) && guild.GetString() is { } gid)
                        await SeedThread(d, gid);
                }
                else if (t == "THREAD_LIST_SYNC")
                {
                    if (d.TryGetProperty("guild_id", out var guild) && guild.GetString() is { } gid &&
                        d.TryGetProperty("threads", out var threads))
                        foreach (var thread in threads.EnumerateArray()) await SeedThread(thread, gid);
                }
                else if (t == "MESSAGE_UPDATE")
                {
                    QueueMessageUpdate(d);
                }
                else if (t == "MESSAGE_DELETE" && d.TryGetProperty("id", out var deletedId))
                {
                    var messageId = deletedId.GetString();
                    if (!string.IsNullOrEmpty(messageId)) await DeleteMessage(messageId!);
                }
            }
            else if (op == 7 || op == 9)
            {
                break;
            }
        }

        cts.Cancel();
        try { await hbTask; } catch { /* ignore */ }

        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
    }

    private static async Task<JsonDocument> ReceiveJson(ClientWebSocket ws)
    {
        var buffer = new byte[1 << 16];
        var sb = new StringBuilder();
        while (true)
        {
            var res = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (res.MessageType == WebSocketMessageType.Close)
                throw new Exception("Gateway closed");

            sb.Append(Encoding.UTF8.GetString(buffer, 0, res.Count));
            if (res.EndOfMessage) break;
        }
        return JsonDocument.Parse(sb.ToString());
    }

    private static Task SendJson(ClientWebSocket ws, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static string GetEnv(string key, string? def = null)
    {
        var v = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrEmpty(v)) return v;
        if (def != null) return def;
        throw new Exception($"Missing required env var: {key}");
    }
}

using System.Globalization;
using System.Text.Json;

internal static class DmBackfill
{
    internal static string[] ParseChannelIds(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        var ids = value.Split(',', StringSplitOptions.TrimEntries);
        if (ids.Any(id => !IsChannelId(id)))
            throw new ArgumentException("DISCORD_DM_CHANNEL_IDS must contain comma-separated Discord channel IDs.");

        return ids.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static bool IsChannelId(string? id)
    {
        return !string.IsNullOrEmpty(id) && id[0] != '0'
            && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var snowflake)
            && snowflake != 0;
    }

    internal static bool IsDirectMessageChannel(JsonElement channel, string expectedId)
    {
        // Discord only returns a DM to its participants. Never accept a guild channel or a group DM.
        return channel.ValueKind == JsonValueKind.Object
            && channel.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && id.GetString() == expectedId
            && channel.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number
            && type.TryGetInt32(out var channelType) && channelType == 1;
    }
}

using System;
using System.Collections.Generic;
using System.Formats.Nrbf;
using System.IO;

namespace DownKyi.Services.Migration;

internal static class LegacyDownloadTaskMapper
{
    public static Dictionary<string, bool> ReadRequestedAssets(ClassRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!record.HasMember("KeyValuePairs") && record.GetInt32("HashSize") == 0 &&
            record.TypeNameMatches(typeof(Dictionary<string, bool>)))
        {
            return new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        var values = record
            .GetArrayRecord("KeyValuePairs")?
            .GetArray(typeof(KeyValuePair<string, bool>[]))
            ?? throw new InvalidDataException("Missing legacy download content entries.");
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in values)
        {
            if (entry is not ClassRecord item || item.GetString("key") is not { } key ||
                !result.TryAdd(key, item.GetBoolean("value")))
            {
                throw new InvalidDataException("Invalid legacy download content entry.");
            }
        }

        return result;
    }
}

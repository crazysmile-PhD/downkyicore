using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;

namespace DownKyi.Core.BiliApi.BiliUtils;

public static class BvId
{
    private static readonly BigInteger XorCode = BigInteger.Parse("23442827791579", CultureInfo.InvariantCulture);
    private static readonly BigInteger MaskCode = BigInteger.Parse("2251799813685247", CultureInfo.InvariantCulture);
    private static readonly BigInteger MaxAid = BigInteger.One << 51;
    private const long Base = 58;

    private const string Data = "FcwAPNKTMug3GV5Lj7EJnHpWsx4tb8haYeviqBz6rkCy12mUSDQX9RdoZf";

    private static readonly FrozenDictionary<char, int> DataMap = CreateDataMap();

    private static FrozenDictionary<char, int> CreateDataMap()
    {
        var dataMap = new Dictionary<char, int>();
        for (var i = 0; i < Data.Length; i++)
        {
            dataMap[Data[i]] = i;
        }

        return dataMap.ToFrozenDictionary();
    }

    public static string Av2Bv(long aid)
    {
        return TryAv2Bv(aid, out var bvid) ? bvid : throw new ArgumentOutOfRangeException(nameof(aid));
    }

    public static bool TryAv2Bv(long aid, [NotNullWhen(true)] out string? bvid)
    {
        if (aid <= 0 || aid >= MaxAid)
        {
            bvid = null;
            return false;
        }

        var bytes = new[] { 'B', 'V', '1', '0', '0', '0', '0', '0', '0', '0', '0', '0' };
        var bvIndex = bytes.Length - 1;

        var tmp = (MaxAid | aid) ^ XorCode;

        while (tmp > 0)
        {
            var index = (int)(tmp % Base);
            bytes[bvIndex] = Data[index];
            tmp /= Base;
            bvIndex--;
        }

        (bytes[3], bytes[9]) = (bytes[9], bytes[3]);
        (bytes[4], bytes[7]) = (bytes[7], bytes[4]);

        bvid = new string(bytes);
        return true;
    }

    public static long Bv2Av(string bvid)
    {
        ArgumentException.ThrowIfNullOrEmpty(bvid);
        return TryBv2Av(bvid, out var aid)
            ? aid
            : throw new ArgumentException("A valid Bilibili BV identifier is required.", nameof(bvid));
    }

    public static bool TryBv2Av(string? bvid, out long aid)
    {
        aid = 0;
        if (bvid == null || bvid.Length != 12 || !bvid.StartsWith("BV1", StringComparison.Ordinal))
        {
            return false;
        }

        var bvidArr = bvid.ToCharArray();

        (bvidArr[3], bvidArr[9]) = (bvidArr[9], bvidArr[3]);
        (bvidArr[4], bvidArr[7]) = (bvidArr[7], bvidArr[4]);

        BigInteger tmp = 0;

        for (var i = 3; i < bvidArr.Length; i++)
        {
            if (!DataMap.TryGetValue(bvidArr[i], out var digit))
            {
                return false;
            }

            tmp = tmp * Base + digit;
        }

        if ((tmp & ~MaskCode) != MaxAid)
        {
            return false;
        }

        aid = (long)((tmp & MaskCode) ^ XorCode);
        return aid > 0;
    }
}

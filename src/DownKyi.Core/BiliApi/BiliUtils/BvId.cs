using System.Collections.Frozen;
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

        return new string(bytes);
    }

    public static long Bv2Av(string bvid)
    {
        ArgumentException.ThrowIfNullOrEmpty(bvid);

        var bvidArr = bvid.ToCharArray();

        (bvidArr[3], bvidArr[9]) = (bvidArr[9], bvidArr[3]);
        (bvidArr[4], bvidArr[7]) = (bvidArr[7], bvidArr[4]);

        BigInteger tmp = 0;

        for (var i = 3; i < bvidArr.Length; i++)
        {
            tmp = tmp * Base + DataMap[bvidArr[i]];
        }

        var result = (tmp & MaskCode) ^ XorCode;

        return (long)result;
    }
}

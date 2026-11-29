using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

[JsonObject]
public class UserInfoForNavigationOrigin : BaseModel
{
    [JsonProperty("data")] public UserInfoForNavigation? Data { get; set; }
}

[JsonObject]
public class UserInfoForNavigation : BaseModel
{
    [JsonProperty("face")] public string? Face { get; set; }

    [JsonProperty("isLogin")] public bool IsLogin { get; set; }

    [JsonProperty("mid")] public long Mid { get; set; }

    [JsonProperty("money")] public float Money { get; set; }

    [JsonProperty("uname")] public string Name { get; set; } = string.Empty;

    [JsonProperty("vipStatus")] public int VipStatus { get; set; }

    [JsonProperty("wallet")] public UserInfoWallet Wallet { get; set; } = new();

    [JsonProperty("wbi_img")] public Wbi? Wbi { get; set; }
}






[JsonObject]
public class UserInfoWallet : BaseModel
{
    [JsonProperty("bcoin_balance")] public float BcoinBalance { get; set; }
    [JsonProperty("coupon_balance")] public float CouponBalance { get; set; }
    [JsonProperty("coupon_due_time")] public long CouponDueTime { get; set; }
    [JsonProperty("mid")] public long Mid { get; set; }
}

[JsonObject]
public class Wbi
{
    [JsonProperty("img_url")] public string ImageAddress { get; set; } = string.Empty;
    [JsonProperty("sub_url")] public string SubAddress { get; set; } = string.Empty;
}

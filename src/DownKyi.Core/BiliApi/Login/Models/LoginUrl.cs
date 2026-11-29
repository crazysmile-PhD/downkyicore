using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Login.Models
{
    [JsonObject]
    public class LoginUrlOrigin : BaseModel
    {
        [JsonProperty("data")] public LoginUrl? Data { get; set; }

        [JsonProperty("code")] public int Code { get; set; }
    }

    [JsonObject]
    public class LoginUrl : BaseModel
    {
        [JsonProperty("qrcode_key")] public string? QrcodeKey { get; set; }
        [JsonProperty("url")] public string? QrCodeAddress { get; set; }
    }
}

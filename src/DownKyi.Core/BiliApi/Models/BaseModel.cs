using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Models;

public abstract class BaseModel
{
    public string ToString(string format = "")
    {
        var jsonSetting = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };

        switch (format)
        {
            case "":
                return JsonConvert.SerializeObject(this);
            case "F":
                return JsonConvert.SerializeObject(this, Formatting.Indented);
            case "N":
                return JsonConvert.SerializeObject(this, Formatting.None, jsonSetting);
            case "FN":
            case "NF":
                return JsonConvert.SerializeObject(this, Formatting.Indented, jsonSetting);
            default:
                return ToString();
        }
    }
}

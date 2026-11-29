namespace DownKyi.Core.BiliApi.DanmakuApi.Models;

public class BiliDanmaku
{
    public long Id { get; set; }
    public int Progress { get; set; }
    public int Mode { get; set; }
    public int Fontsize { get; set; }
    public uint Color { get; set; }
    public string MidHash { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public long Ctime { get; set; }

    public int Weight { get; set; }

    public int Pool { get; set; }

    public override string ToString()
    {
        string separator = "\n";
        return $"id: {Id}{separator}" +
               $"progress: {Progress}{separator}" +
               $"mode: {Mode}{separator}" +
               $"fontsize: {Fontsize}{separator}" +
               $"color: {Color}{separator}" +
               $"midHash: {MidHash}{separator}" +
               $"content: {Content}{separator}" +
               $"ctime: {Ctime}{separator}" +
               $"weight: {Weight}{separator}" +
               $"pool: {Pool}";
    }
}

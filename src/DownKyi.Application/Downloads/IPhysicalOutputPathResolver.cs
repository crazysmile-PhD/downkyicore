namespace DownKyi.Application.Downloads;

public interface IPhysicalOutputPathResolver
{
    string ResolvePhysicalBasePath(string logicalBasePath);
}

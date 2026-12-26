namespace EnergyStarNext;

/// <summary>主界面“被节流的后台进程”列表行：Name 为小写 exe 名，Display 为“名称 (PID)”。</summary>
public sealed class ProcRow
{
    public string Name { get; init; } = "";
    public string Display { get; init; } = "";
}

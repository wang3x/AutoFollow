using System.Numerics;

namespace AutoFollow.Movement;

/// <summary>
/// 寻路跟随门面：自动选择可用寻路后端 —— 优先 Navex（支持国服），
/// 未安装时回退 vnavmesh。两者对外接口一致，FollowEngine 无感知。
/// </summary>
public sealed class VnavmeshFollow
{
    private readonly IPC.VnavmeshIPC _vnav;
    private readonly IPC.NavexIPC? _navex;

    public VnavmeshFollow(IPC.VnavmeshIPC vnav, IPC.NavexIPC? navex = null)
    {
        _vnav = vnav;
        _navex = navex;
    }

    private bool UseNavex => _navex?.IsAvailable == true;

    public bool IsAvailable => UseNavex || _vnav.IsAvailable;

    /// <summary>当前实际使用的寻路插件名（状态显示/诊断用）</summary>
    public string ProviderName => UseNavex ? "Navex" : _vnav.IsAvailable ? "vnavmesh" : "未连接";

    /// <summary>NavMesh 是否已就绪（实时）。过图后重建期间为 false，此时发移动指令会被丢弃。</summary>
    public bool IsNavReady => UseNavex ? _navex!.IsNavReady : _vnav.IsNavReady;

    /// <summary>指定移动方式（飞行/步行）所需的导航数据是否已就绪。</summary>
    public bool IsReadyFor(bool fly) => UseNavex ? _navex!.IsReadyFor(fly) : _vnav.IsNavReady;

    public bool IsMoving => UseNavex ? _navex!.IsMoving() : _vnav.IsMoving();

    public void MoveTo(Vector3 from, Vector3 destination, Vector3? fallbackDestination = null)
    {
        if (UseNavex) _navex!.MoveToPosition(from, destination, fallbackDestination);
        else if (_vnav.IsAvailable) _vnav.MoveToPositionAsync(from, destination, fallbackDestination);
    }

    public void Stop()
    {
        if (UseNavex) _navex!.Stop();
        else if (_vnav.IsAvailable) _vnav.Stop();
    }

    /// <summary>使所有挂起的寻路结果失效（防止旧 MoveTo 结果晚到覆盖后续移动）</summary>
    public void InvalidatePaths()
    {
        if (UseNavex) _navex!.InvalidatePaths();
        else if (_vnav.IsAvailable) _vnav.InvalidatePaths();
    }

    /// <summary>向旗标移动的插件命令（飞行 / 步行）</summary>
    public string FlagMoveCommand(bool fly) =>
        UseNavex ? _navex!.FlagMoveCommand(fly) : (fly ? "/vnav flyflag" : "/vnav moveflag");

    /// <summary>停止移动的插件命令</summary>
    public string StopCommand => UseNavex ? _navex!.StopCommand : "/vnav stop";
}

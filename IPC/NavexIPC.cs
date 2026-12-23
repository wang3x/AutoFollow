using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using AutoFollow.Windows;

namespace AutoFollow.IPC;

/// <summary>
/// Navex IPC —— 新版寻路插件（支持国服）。
/// 通过 Navex.Move.To 下发移动（Navex 内部异步算路，算完自动驱动角色），
/// 通过 Navex.Plan.GetInfo 轮询规划结果：主目标算不出路时自动改用 fallback 备用目标。
/// 与 VnavmeshIPC 暴露相同的调用面，由 Movement.VnavmeshFollow 统一选择后端。
/// </summary>
public sealed class NavexIPC : IDisposable
{
    // Navex.Core.Navigation.Enums.NavigationMode
    private const int ModeGround = 1;

    // Navex.Core.Navigation.Enums.NavigationPlanState
    private const int StatePlanning = 1;
    private const int StateReady = 2;
    private const int StateMoving = 3;
    private const int StatePaused = 4;

    // Navex 规划结束（终态）码：Arrived=5, Canceled=6, UserCanceled=7, PlanFailed=8, StuckAborted=9
    private const int StatePlanFailed = 8;

    private readonly IDalamudPluginInterface _pi;
    private readonly DebugLog _debugLog;
    private readonly IFramework? _framework;

    private ICallGateSubscriber<ulong>? _moveCurrentPlanId;
    private ICallGateSubscriber<Vector3, int, float, ulong>? _moveTo;
    private ICallGateSubscriber<object>? _moveStop;
    private ICallGateSubscriber<bool>? _navIsGroundReady;
    private ICallGateSubscriber<bool>? _navIsFlightReady;
    private ICallGateSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3> Waypoints)>? _planGetInfo;
    private ICallGateSubscriber<ulong, bool>? _planCancel;
    private ICallGateSubscriber<ulong, object>? _planRelease;

    private bool _connectionAttempted;
    private DateTime _lastConnectAttempt = DateTime.MinValue;
    private bool _isAvailable;
    private bool _unavailableLogged;

    private int _pathfindVersion;

    // 挂起中的规划（用于 fallback 与清理；均在主线程访问）
    private ulong _pendingPlanId;
    private int _pendingVersion;
    private Vector3? _pendingFallback;
    private DateTime _pendingSince;
    private bool _pendingStarted;

    private DateTime _lastErrorNotice = DateTime.MinValue;
    private string? _lastErrorText;

    public NavexIPC(IDalamudPluginInterface pi, DebugLog debugLog, IFramework? framework = null)
    {
        _pi = pi;
        _debugLog = debugLog;
        _framework = framework;
        if (_framework != null)
            _framework.Update += OnFrameworkUpdate;
    }

    /// <summary>Navex 插件是否已连接（连接成功一次后不再变化，不代表导航数据已就绪）</summary>
    public bool IsAvailable
    {
        get
        {
            if (_isAvailable) return true;
            if (_connectionAttempted && (DateTime.UtcNow - _lastConnectAttempt).TotalSeconds < 10) return false;
            TryConnect();
            return _isAvailable;
        }
    }

    private void TryConnect()
    {
        _connectionAttempted = true;
        _lastConnectAttempt = DateTime.UtcNow;
        try
        {
            _moveCurrentPlanId = _pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
            _moveTo = _pi.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
            _moveStop = _pi.GetIpcSubscriber<object>("Navex.Move.Stop");
            _navIsGroundReady = _pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
            _navIsFlightReady = _pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady");
            _planGetInfo = _pi.GetIpcSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, Vector3? Destination, List<Vector3> Waypoints)>("Navex.Plan.GetInfo");
            _planCancel = _pi.GetIpcSubscriber<ulong, bool>("Navex.Plan.Cancel");
            _planRelease = _pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release");

            // 可用性判定：能成功调用任一 IPC 即视为已连接。
            // 不能用 Nav.IsReady / IsGroundReady 判断 —— 它们表示"导航数据是否已生成"，
            // 刚进图/过图重建期间为 false，据此判可用会导致整个寻路永久失效。
            // CurrentPlanID 在任何区域都可安全调用。
            var probe = _moveCurrentPlanId.InvokeFunc();
            _isAvailable = true;
            _debugLog.Log("IPC", $"Navex connected (CurrentPlanID={probe}, GroundReady={SafeGroundReady()}, FlightReady={SafeFlightReady()})");
        }
        catch (Exception ex)
        {
            _isAvailable = false;
            if (!_unavailableLogged)
            {
                _unavailableLogged = true;
                Log.Info($"Navex not available: {ex.Message}");
            }
        }
    }

    private bool SafeGroundReady()
    {
        try { return _navIsGroundReady?.InvokeFunc() ?? false; } catch { return false; }
    }

    private bool SafeFlightReady()
    {
        try { return _navIsFlightReady?.InvokeFunc() ?? false; } catch { return false; }
    }

    /// <summary>地面导航数据是否已就绪（跟随移动只走地面，所以 IsNavReady 取地面就绪）</summary>
    public bool IsNavReady => IsAvailable && SafeGroundReady();

    /// <summary>指定移动方式（飞行/步行）所需的导航数据是否已就绪</summary>
    public bool IsReadyFor(bool fly)
    {
        if (!IsAvailable) return false;
        return fly ? SafeFlightReady() : SafeGroundReady();
    }

    private ulong SafeCurrentPlanId()
    {
        try { return _moveCurrentPlanId?.InvokeFunc() ?? 0UL; } catch { return 0UL; }
    }

    public bool IsMoving() => SafeCurrentPlanId() != 0UL;

    private void ReportError(string msg)
    {
        _debugLog.Log("IPC", msg);
        var now = DateTime.UtcNow;
        if (msg == _lastErrorText && (now - _lastErrorNotice).TotalSeconds < 10) return;
        _lastErrorText = msg;
        _lastErrorNotice = now;

        var text = $"[强效跟随] 寻路异常: {msg}";
        if (_framework != null)
        {
            try { _framework.RunOnFrameworkThread(() => Log.Notice(text)); }
            catch { Log.Info(text); }
        }
        else
        {
            Log.Info(text);
        }
    }

    private ulong TryStartMove(Vector3 destination)
    {
        try
        {
            return _moveTo?.InvokeFunc(destination, ModeGround, 0f) ?? 0UL;
        }
        catch (Exception ex)
        {
            // Navex 被卸载/重载时 IPC 会失效：重置可用性，下一轮重新探测
            _isAvailable = false;
            _connectionAttempted = false;
            ReportError($"Move.To: {ex.GetType().Name}: {ex.Message}");
            return 0UL;
        }
    }

    /// <summary>
    /// 下发移动（主线程调用；Navex 内部异步算路，不阻塞）。
    /// 主目标被拒绝或算不出路时自动改用 fallbackDestination（如穿线延伸点不可达时退回原最后坐标）。
    /// </summary>
    public void MoveToPosition(Vector3 from, Vector3 destination, Vector3? fallbackDestination = null)
    {
        if (!IsAvailable) { _debugLog.Log("IPC", "Navex unavailable"); return; }

        var version = Interlocked.Increment(ref _pathfindVersion);
        _debugLog.Log("IPC", $"Navex move v{version} ({destination.X:F1},{destination.Y:F1},{destination.Z:F1})");

        // 旧挂起规划作废（Move.To 内部也会停掉旧规划，这里顺手清理）
        ClearPending();

        var primaryId = TryStartMove(destination);
        if (primaryId != 0UL)
        {
            _pendingPlanId = primaryId;
            _pendingVersion = version;
            _pendingFallback = fallbackDestination;
            _pendingStarted = false;
            _pendingSince = DateTime.UtcNow;
            return;
        }

        if (fallbackDestination != null)
        {
            _debugLog.Log("move", $"primary Move.To rejected, fallback to ({fallbackDestination.Value.X:F1},{fallbackDestination.Value.Y:F1},{fallbackDestination.Value.Z:F1})");
            var fbId = TryStartMove(fallbackDestination.Value);
            if (fbId != 0UL)
            {
                _pendingPlanId = fbId;
                _pendingVersion = version;
                _pendingFallback = null;
                _pendingStarted = false;
                _pendingSince = DateTime.UtcNow;
                return;
            }
        }

        _debugLog.Log("move", "Navex Move.To rejected (nav data not ready or target unreachable)");
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        PollPending();
    }

    /// <summary>主线程轮询挂起规划的结果：PlanFailed 时尝试 fallback，终态时释放</summary>
    private void PollPending()
    {
        if (_pendingPlanId == 0UL) return;

        if (_pendingVersion != Volatile.Read(ref _pathfindVersion))
        {
            ClearPending();
            return;
        }

        var planId = _pendingPlanId;
        var state = QueryPlanState(planId);
        if (state < 0)
        {
            // IPC 不可用 / 规划已被移除
            _pendingPlanId = 0UL;
            return;
        }

        if (state == StatePlanning)
        {
            if ((DateTime.UtcNow - _pendingSince).TotalSeconds > 12)
            {
                _debugLog.Log("move", "Navex 算路超时");
                ClearPending();
            }
            return;
        }

        if (state is StateReady or StateMoving or StatePaused)
        {
            if (SafeCurrentPlanId() == planId)
            {
                if (!_pendingStarted)
                {
                    _pendingStarted = true;
                    _pendingFallback = null; // 已开始执行，不再需要备用目标
                    _debugLog.Log("move", $"Navex 算路完成 (state={state})");
                }
                return; // 继续跟踪到终态再释放
            }

            // 已被停止/替换：Navex 不会执行它，清理掉
            _debugLog.Log("move", $"Navex 规划已失效 (state={state})");
            ClearPending();
            return;
        }

        if (state == StatePlanFailed && _pendingFallback is { } fb)
        {
            _debugLog.Log("move", $"primary path not found, fallback to ({fb.X:F1},{fb.Y:F1},{fb.Z:F1})");
            _pendingPlanId = 0UL;
            ReleasePlan(planId);
            var fbId = TryStartMove(fb);
            if (fbId != 0UL)
            {
                _pendingPlanId = fbId;
                _pendingFallback = null;
                _pendingStarted = false;
                _pendingSince = DateTime.UtcNow;
            }
            return;
        }

        _debugLog.Log("move", $"Navex 规划结束 (state={state})");
        ClearPending();
    }

    private int QueryPlanState(ulong planId)
    {
        try
        {
            var info = _planGetInfo!.InvokeFunc(planId);
            return info.State;
        }
        catch
        {
            return -1;
        }
    }

    private void ReleasePlan(ulong planId)
    {
        if (planId == 0UL) return;
        try { _planRelease?.InvokeAction(planId); } catch { }
    }

    private void CancelPlan(ulong planId)
    {
        if (planId == 0UL) return;
        try { _planCancel?.InvokeFunc(planId); } catch { }
    }

    /// <summary>取消并释放挂起规划</summary>
    private void ClearPending()
    {
        if (_pendingPlanId == 0UL) return;
        var id = _pendingPlanId;
        _pendingPlanId = 0UL;
        _pendingFallback = null;
        _pendingStarted = false;
        CancelPlan(id);
        ReleasePlan(id);
    }

    public void Stop()
    {
        try { _moveStop?.InvokeAction(); _debugLog.Log("move", "stop"); } catch { }
        ClearPending();
    }

    /// <summary>使所有挂起的寻路结果失效（防止旧 MoveTo 结果晚到覆盖后续移动）</summary>
    public void InvalidatePaths()
    {
        Interlocked.Increment(ref _pathfindVersion);
        ClearPending();
        _debugLog.Log("move", "invalidate pending paths");
    }

    /// <summary>向旗标移动的 Navex 命令（飞行 / 地面）</summary>
    public string FlagMoveCommand(bool fly) => fly ? "/nx move flag flight" : "/nx move flag ground";

    /// <summary>停止移动的 Navex 命令</summary>
    public string StopCommand => "/nx move stop";

    public void Dispose()
    {
        if (_framework != null)
            _framework.Update -= OnFrameworkUpdate;
        Stop();
    }
}

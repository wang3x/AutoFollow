using System.Numerics;
using ImGuiNET;
using AutoFollow.IPC;
using AutoFollow.Models;
namespace AutoFollow.Windows;

public sealed class DebugWindow
{
    private readonly DebugLog _log;
    private readonly PluginStatusChecker _statusChecker;
    private readonly FollowConfig _config;
    private readonly Func<Vector3?> _getPlayerPos;
    private readonly Func<Vector3?> _getTargetPos;
    private readonly Action<Vector3> _onManualMove;
    private readonly Action _onSave;
    private readonly Action _onCommandReload;
    private readonly Action _onMoveFlag;
    private readonly Action _onFlyFlag;
    private readonly Action _onStop;
    private readonly Func<ushort?> _getTerritory;
    // 状态栏
    private readonly Func<FollowState> _getState;
    private readonly Func<string?> _getTargetName;
    private readonly Func<float> _getDistance;
    private readonly Func<bool> _getInCombat;
    private readonly Action _onClearTarget;

    private bool _autoScroll = true;
    private string _filter = "";
    private bool _waitingForKey;
    private string _hotkeyButtonLabel = "";
    // 按键捕获：用 IKeyState（真实游戏按键状态）检测上升沿，不受 ImGui 焦点限制
    private readonly Func<Dalamud.Game.ClientState.Keys.VirtualKey, bool>? _getKeyState;
    private readonly bool[] _prevKeyDown = new bool[256];

    // ── 循环插件命令：预设下拉 + 测试发送 ──
    // 延迟解析：DebugWindow 构造时 IPCService 还没建（首帧才初始化），所以传函数而不是实例
    private readonly Func<CommandLoopController?>? _getLoopController;
    private int _presetIndex = -1;      // -1 = 尚未初始化，首次绘制时按当前命令反查
    private string _presetHint = "";    // 上次填入/匹配到的预设提示
    private float _manualX, _manualY, _manualZ;
    private DateTime _lastScan;

    public bool IsOpen { get; set; } = false;

    public DebugWindow(DebugLog log, PluginStatusChecker statusChecker,
        FollowConfig config, Func<Vector3?> getPlayerPos, Func<Vector3?> getTargetPos,
        Action<Vector3> onManualMove, Action onSave, Action onCommandReload,
        Func<FollowState> getState, Func<string?> getTargetName, Func<float> getDistance,
        Func<bool> getInCombat, Action onClearTarget,
        Action onMoveFlag, Action onFlyFlag, Action onStop, Func<ushort?> getTerritory,
        Func<Dalamud.Game.ClientState.Keys.VirtualKey, bool>? getKeyState = null,
        Func<CommandLoopController?>? getLoopController = null)
    {
        _log = log; _statusChecker = statusChecker; _config = config;
        _getPlayerPos = getPlayerPos; _getTargetPos = getTargetPos;
        _onManualMove = onManualMove; _onSave = onSave; _onCommandReload = onCommandReload;
        _getState = getState; _getTargetName = getTargetName; _getDistance = getDistance;
        _getInCombat = getInCombat; _onClearTarget = onClearTarget; _onMoveFlag = onMoveFlag; _onFlyFlag = onFlyFlag; _onStop = onStop; _getTerritory = getTerritory;
        _getKeyState = getKeyState;
        _getLoopController = getLoopController;
    }

    public void Draw()
    {
        if (!IsOpen) return;
        ImGui.SetNextWindowSize(new Vector2(680, 420), ImGuiCond.FirstUseEver);
        var open = IsOpen;

        if (!ImGui.Begin("强效跟随", ref open, ImGuiWindowFlags.NoScrollbar)) { IsOpen = open; ImGui.End(); return; }
        IsOpen = open;

        // ════════ 状态栏（常驻显示） ════════
        DrawStatusBar();

        ImGui.BeginTabBar("##tabs", ImGuiTabBarFlags.None);
        if (ImGui.BeginTabItem("设置")) { DrawSettingsTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("坐标")) { DrawCoordTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("插件状态")) { DrawStatusTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("使用说明")) { DrawHelpTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("地图黑名单")) { DrawBlacklistTab(); ImGui.EndTabItem(); }
        if (ImGui.BeginTabItem("指令日志")) { DrawLogTab(); ImGui.EndTabItem(); }
        ImGui.EndTabBar();
        ImGui.End();
    }

    private void DrawStatusBar()
    {
        var state = _getState();
        var target = _getTargetName();
        var dist = _getDistance();

        var isPaused = state is FollowState.Combat or FollowState.Paused or FollowState.EmergencyStopped or FollowState.TargetLost;
        var inCombat = _getInCombat();
        var stateStr = isPaused ? "暂停中" : "跟随中";
        var stateColor = isPaused ? new Vector4(1, 0.5f, 0, 1) : new Vector4(0, 1, 0, 1);
        var combatColor = inCombat ? new Vector4(1, 0.3f, 0, 1) : new Vector4(0.5f, 0.8f, 1, 1);
        var combatStr = inCombat ? "战斗中" : "非战斗";

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 2));
        ImGui.PushStyleColor(ImGuiCol.Text, stateColor);
        ImGui.TextUnformatted($" {stateStr} ");
        ImGui.PopStyleColor();
        ImGui.SameLine();
        ImGui.TextUnformatted($"目标: {target ?? "无"}");
        ImGui.SameLine();
        var distStr = dist > 150f ? "--" : dist < 100f ? $"{dist:F2}" : $"{dist:F1}";
        ImGui.TextUnformatted($"距离: {distStr}y");
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, combatColor);
        ImGui.TextUnformatted($" [{combatStr}]");
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
        ImGui.Separator();
    }

    private void DrawFilterButton(string label, ref string filter, string keyword, Vector4 color)
    {
        var exclude = "!" + keyword;
        var active = filter.Contains(exclude);
        if (!active)
            ImGui.PushStyleColor(ImGuiCol.Button, color * 0.6f);
        else
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.3f, 0.3f, 0.3f, 1));
        if (ImGui.Button(label))
        {
            if (filter.Contains(exclude))
                filter = filter.Replace(exclude, "").Trim();
            else
                filter = (filter + " " + exclude).Trim();
        }
        ImGui.PopStyleColor();
    }

    private void DrawLogTab()
    {
        ImGui.Checkbox("自动滚动", ref _autoScroll); ImGui.SameLine();
        ImGui.SetNextItemWidth(100); ImGui.InputText("过滤", ref _filter, 128); ImGui.SameLine();
        if (ImGui.Button("清空")) _log.Clear(); ImGui.SameLine();
        var e = _log.Enabled; if (ImGui.Checkbox("启用日志", ref e)) _log.Enabled = e;
        ImGui.SameLine();
        if (ImGui.Button("复制"))
        {
            var sb = new System.Text.StringBuilder(4096);
            foreach (var entry2 in _log.Entries)
            {
                if (!string.IsNullOrEmpty(_filter) && !$"{entry2.Category} {entry2.Message}".Contains(_filter, StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append('[').Append(entry2.Timestamp.ToString("HH:mm:ss.fff")).Append("] [").Append(entry2.Category).Append("] ").AppendLine(entry2.Message);
            }
            ImGui.SetClipboardText(sb.ToString());
        }
        ImGui.Separator();
        // 类别过滤按钮
        DrawFilterButton("IPC", ref _filter, "IPC", new Vector4(0,1,0,1));
        ImGui.SameLine();
        DrawFilterButton("移动", ref _filter, "移动", new Vector4(0.5f,0.5f,1,1));
        ImGui.SameLine();
        DrawFilterButton("状态", ref _filter, "状态", new Vector4(1,1,0,1));
        ImGui.SameLine();
        DrawFilterButton("引擎", ref _filter, "引擎", new Vector4(0,1,1,1));
        ImGui.SameLine();
        DrawFilterButton("命令", ref _filter, "命令", new Vector4(1,1,1,1));
        ImGui.SameLine();
        DrawFilterButton("sprint", ref _filter, "sprint", new Vector4(0.6f,0.8f,1,1));
        ImGui.Separator();
        // 解析排除规则（!keyword）
        var excluded = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.StartsWith('!')).Select(w => w.TrimStart('!')).ToList();
        // 逐行显示+颜色
        ImGui.BeginChild("##logscroll", new Vector2(0, 0), false);
        foreach (var entry in _log.Entries)
        {
            // 排除匹配
            if (excluded.Any(e => entry.Category.Contains(e, StringComparison.OrdinalIgnoreCase))) continue;
            // 包含匹配（仅非排除词）
            var include = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !w.StartsWith('!')).ToList();
            if (include.Any() && !include.Any(i => $"{entry.Category} {entry.Message}".Contains(i, StringComparison.OrdinalIgnoreCase))) continue;
            var c = entry.Category switch
            {
                "IPC" => new Vector4(0,1,0,1),
                "move" or "移动" => new Vector4(0.5f,0.5f,1,1),
                "state" or "状态" => new Vector4(1,1,0,1),
                "引擎" => new Vector4(0,1,1,1),
                "sprint" => new Vector4(0.6f,0.8f,1,1),
                _ => new Vector4(1,1,1,1),
            };
            var line = $"[{entry.Timestamp:HH:mm:ss.fff}] [{entry.Category}] {entry.Message}";
            ImGui.PushStyleColor(ImGuiCol.Text, c);
            ImGui.Selectable(line, false);
            ImGui.PopStyleColor();
        }
        if (_autoScroll) ImGui.SetScrollHereY(1.0f);
        ImGui.EndChild();
    }

    private void DrawStatusTab()
    {
        if (ImGui.Button("重新检测")) { _statusChecker.ScanAll(); _lastScan = DateTime.Now; }
        ImGui.SameLine();
        if (_lastScan.Ticks > 0) ImGui.TextUnformatted($"上次检测: {_lastScan:HH:mm:ss}");
        else ImGui.TextUnformatted("点击按钮扫描已安装的插件");
        ImGui.Separator();
        ImGui.BeginChild("##st", new Vector2(0,0), false);
        DrawGroup("寻路导航", r => r.Kind == PluginKind.Pathfinding);
        DrawGroup("战斗辅助", r => r.Kind == PluginKind.Combat);
        DrawGroup("自动输出", r => r.Kind == PluginKind.Rotation);
        ImGui.EndChild();
    }

    private void DrawGroup(string name, Func<PluginCheck, bool> f)
    {
        var list = _statusChecker.Results.Where(f).ToList(); if (list.Count == 0) return;
        if (ImGui.CollapsingHeader($"{name} ({list.Count})", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (!ImGui.BeginTable("##t", 3, ImGuiTableFlags.Borders|ImGuiTableFlags.RowBg|ImGuiTableFlags.SizingStretchProp)) return;
            ImGui.TableSetupColumn("插件", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 60);
            ImGui.TableSetupColumn("信息", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableHeadersRow();
            foreach (var p in list) { ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Name);
                ImGui.TableNextColumn(); ImGui.TextColored(p.Status==PluginStatus.Connected?new Vector4(0,1,0,1):new Vector4(1,0.5f,0,1), p.Status==PluginStatus.Connected?"已连接":"未连接");
                ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Message); }
            ImGui.EndTable();
        }
    }

    private void DrawCoordTab()
    {
        ImGui.BeginChild("##ct", new Vector2(0,0), false);

        ImGui.TextUnformatted("--- 玩家坐标 ---");
        var pp = _getPlayerPos();
        ImGui.TextUnformatted(pp != null ? $"X: {pp.Value.X:F2}  Y: {pp.Value.Y:F2}  Z: {pp.Value.Z:F2}" : "无法获取");

        ImGui.Spacing();
        ImGui.TextUnformatted("--- 跟随目标坐标 ---");
        var tp = _getTargetPos();
        ImGui.TextUnformatted(tp != null ? $"X: {tp.Value.X:F2}  Y: {tp.Value.Y:F2}  Z: {tp.Value.Z:F2}" : "无目标");

        ImGui.Spacing();
        ImGui.TextUnformatted("--- flag坐标 ---");
        if (ImGui.Button("步行至flag坐标"))
            _onMoveFlag();
        ImGui.SameLine();
        if (ImGui.Button("飞行至flag坐标"))
            _onFlyFlag();
        ImGui.SameLine();
        if (ImGui.Button("停止移动"))
            _onStop();
        ImGui.TextUnformatted("《飞行至flag坐标会自动上坐骑，跨区自动传送》");

        ImGui.Spacing();
        ImGui.TextUnformatted("--- 手动移动 ---");
        ImGui.SetNextItemWidth(80); ImGui.InputFloat("X##mx", ref _manualX); ImGui.SameLine();
        ImGui.SetNextItemWidth(80); ImGui.InputFloat("Y##my", ref _manualY); ImGui.SameLine();
        ImGui.SetNextItemWidth(80); ImGui.InputFloat("Z##mz", ref _manualZ);
        if (ImGui.Button("移动到坐标")) { _onManualMove(new Vector3(_manualX, _manualY, _manualZ)); }
        ImGui.SameLine();
        if (ImGui.Button("复制玩家坐标")) { if (pp != null) { _manualX = pp.Value.X; _manualY = pp.Value.Y; _manualZ = pp.Value.Z; } }
        ImGui.SameLine();

        ImGui.EndChild();
    }

    private void DrawSettingsTab()
    {
        ImGui.BeginChild("##ss", new Vector2(0, 0), false);

        // ── 距离阈值（默认打开） ──
        if (ImGui.CollapsingHeader("距离阈值", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ImGui.BeginTable("##dist", 2, ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("val", ImGuiTableColumnFlags.WidthFixed, 140);

                DrawDragRow("【战斗中】停步 (y)", _config.CombatEnterRange, 0.5f, 0f, 50f,
                    v => _config.CombatEnterRange = v,
                    "战斗中：与目标距离 ≤ 此值时暂停跟随、恢复循环插件输出");
                DrawDragRow("【战斗中】恢复 (y)", _config.CombatExitRange, 0.5f, 0f, 200f,
                    v => _config.CombatExitRange = v,
                    "战斗中：与目标距离 > 此值时恢复跟随、暂停循环插件输出");
                DrawDragRow("【非战斗】停步 (y)", _config.NonCombatEnterRange, 0.5f, 0f, 30f,
                    v => _config.NonCombatEnterRange = v,
                    "非战斗：与目标距离 ≤ 此值时停步（纯粹防贴脸，没有战斗顾虑可设小一点）");
                DrawDragRow("【非战斗】恢复 (y)", _config.NonCombatExitRange, 0.5f, 0f, 50f,
                    v => _config.NonCombatExitRange = v,
                    "非战斗：与目标距离 > 此值时恢复跟随。需大于上面的停步值，否则会在边界反复抖动");
                DrawDragRow("扫描间隔 (秒)", _config.ScanInterval, 0.1f, 0.5f, 10f,
                    v => _config.ScanInterval = v,
                    "每 N 秒检测一次目标坐标，越大更新越少停顿越少");
                DrawDragRow("疾跑触发 (y)", _config.SprintThreshold, 0.5f, 0f, 100f,
                    v => _config.SprintThreshold = v,
                    "目标距离超过此值时自动开启疾跑");
                DrawDragRow("移动阈值 (y)", _config.MoveThreshold, 0.5f, 0.5f, 20f,
                    v => _config.MoveThreshold = v,
                    "目标移动超过此距离才发新路径，越大停顿越少精度越低");

                ImGui.EndTable();
            }

            ImGui.Separator();
            var bossCircle = _config.BossCircleStop;
            if (ImGui.Checkbox("Boss战按目标圈停步##bossCircle", ref bossCircle))
                { _config.BossCircleStop = bossCircle; _onSave(); }
            ImGui.TextDisabled("开启后：跟随目标正在打 Boss 时，改为「离 Boss 目标圈外沿」判定停步，不再贴到坦克身边；小怪仍按原逻辑");

            if (_config.BossCircleStop)
            {
                if (ImGui.BeginTable("##bossCircleTbl", 2, ImGuiTableFlags.SizingStretchProp))
                {
                    ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("val", ImGuiTableColumnFlags.WidthFixed, 140);
                    DrawDragRow("近战停步 (y)", _config.BossStopMelee, 0.5f, 0f, 30f,
                        v => _config.BossStopMelee = v,
                        "近战类（坦克 / 近战DPS）与 Boss 目标圈外沿的距离 ≤ 此值时停步；0 表示贴到圈边");
                    DrawDragRow("远程停步 (y)", _config.BossStopRanged, 0.5f, 0f, 30f,
                        v => _config.BossStopRanged = v,
                        "远程类（远程DPS / 法系DPS / 治疗）与 Boss 目标圈外沿的距离 ≤ 此值时停步");
                    DrawDragRow("Boss识别范围 (y)", _config.BossScanRange, 1f, 10f, 120f,
                        v => _config.BossScanRange = v,
                        "只有距玩家在此范围内的 Boss 才参与判定；范围外的 Boss 会被忽略，继续按跟随目标距离判定");
                    ImGui.EndTable();
                }

                ImGui.TextDisabled("近战停步：坦克 / 近战DPS    远程停步：远程DPS / 法系DPS / 治疗（按当前职业自动取用，可手调）");
                ImGui.TextDisabled("Boss 判定：以玩家当前实际最大生命值为基准（含等级同步），敌人50级以上 >20倍、50级以下 >10倍");
            }

            ImGui.Separator();
            if (ImGui.Button("恢复默认")) { ResetDistanceDefaults(); _onSave(); }
        }

        // ── 其他控制（默认打开） ──
        if (ImGui.CollapsingHeader("其他控制", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var cont = _config.ContinueOnTargetLost;
            if (ImGui.Checkbox("目标丢失后继续前往最后位置##continueOnLost", ref cont))
                { _config.ContinueOnTargetLost = cont; _onSave(); }
            ImGui.TextDisabled("跟随目标消失时，自动前往其最后所在位置，到达后停下待命；目标重现(≤100y)自动接回跟随");
            if (_config.ContinueOnTargetLost)
            {
                var crossKey = (int)_config.CrossLineKey;
                ImGui.Text("穿线自动移动键:");
                ImGui.SameLine();
                DrawHotkeySelector("穿线键##crossLineKey", ref crossKey,
                    vk => { _config.CrossLineKey = (Dalamud.Game.ClientState.Keys.VirtualKey)vk; _onSave(); });
                ImGui.SameLine();
                var hold = _config.CrossLineKeyIsHold;
                if (ImGui.Checkbox("按住型##crossLineHold", ref hold))
                    { _config.CrossLineKeyIsHold = hold; _onSave(); }
                ImGui.TextDisabled(_config.CrossLineKeyIsHold
                    ? "该键需持续按住才能移动（如 W），穿线期间一直按着，结束后松开"
                    : "该键按一下即持续移动（如 R=自动奔跑），穿线期间按一次，结束后再按一次取消");
                ImGui.TextColored(new Vector4(1f, 0.8f, 0.2f, 1f),
                    "注意：穿线自动移动通过系统按键模拟实现，仅当游戏窗口保持在前台时才能生效。");
            }

            var autoZone = _config.AutoFollowAfterZoneChange;
            if (ImGui.Checkbox("换图后自动恢复跟随##autoFollowZone", ref autoZone))
                { _config.AutoFollowAfterZoneChange = autoZone; _onSave(); }
            ImGui.TextDisabled("切换地图后自动寻找上一个跟随目标并恢复跟随");

            var autoTp = _config.AutoAcceptTeleport;
            if (ImGui.Checkbox("自动接受队友传送邀请##autoAcceptTp", ref autoTp))
                { _config.AutoAcceptTeleport = autoTp; _onSave(); }
            ImGui.TextDisabled("跟随中自动点「是」接受队友发起的跨区域传送邀请");

            var pauseDuty = _config.PauseOnDutyComplete;
            if (ImGui.Checkbox("副本通关后停止并复位##pauseOnDuty", ref pauseDuty))
                { _config.PauseOnDutyComplete = pauseDuty; _onSave(); }
            ImGui.TextDisabled("通关副本（最后一个BOSS击杀）时立即停止跟随、清空目标并恢复循环输出，迷你窗回到刚加载时的「跟随」状态");
        }

        // ── 疾跑/坐骑（默认关闭） ──
        if (ImGui.CollapsingHeader("疾跑 / 坐骑"))
        {
            var spr = _config.SprintEnabled;
            if (ImGui.Checkbox("启用疾跑##sprintEnabled", ref spr))
            { _config.SprintEnabled = spr; if (spr) _config.UseMount = false; }
            var mount = _config.UseMount;
            if (ImGui.Checkbox("使用坐骑##useMount", ref mount))
            { _config.UseMount = mount; if (mount) _config.SprintEnabled = false; }
            if (_config.SprintEnabled)
            {
                var ao = _config.SprintAlwaysOn;
                if (ImGui.Checkbox("无脑疾跑##sprintAlwaysOn", ref ao)) _config.SprintAlwaysOn = ao;
                if (!ao)
                {
                    var v = _config.SprintOnlyInCombat;
                    if (ImGui.Checkbox("仅战斗疾跑##sprintCombatOnly", ref v)) _config.SprintOnlyInCombat = v;
                    ImGui.TextDisabled("距离 > 疾跑阈值或目标疾跑时自动开启");
                }
            }
        }

        // ── 聊天消息（默认关闭） ──
        if (ImGui.CollapsingHeader("聊天消息"))
        {
            var v = _config.ChatOutput;
            if (ImGui.Checkbox("启用聊天提示##chatOutput", ref v)) { _config.ChatOutput = v; _onSave(); }
            ImGui.TextDisabled("关闭后关键状态变更仍会输出到指令日志");
        }

        // ── 完全初始化热键（默认关闭） ──
        if (ImGui.CollapsingHeader("完全初始化热键"))
        {
            var ki = (int)_config.ResetKey;
            DrawHotkeySelector("热键##resetKey", ref ki,
                vk => { _config.ResetKey = (Dalamud.Game.ClientState.Keys.VirtualKey)vk; _onSave(); });
            ImGui.TextDisabled("按一下立即完全复位：停止寻路、清除跟随目标、迷你窗回到「跟随」，等同刚加载插件");
            ImGui.TextDisabled("不显示任何状态提示；设为「未设置」即关闭该热键");
        }

        // ── 循环插件命令（默认关闭） ──
        if (ImGui.CollapsingHeader("循环插件命令"))
        {
            DrawLoopCommandSection();
        }

        // ── Mini 窗口按钮颜色（默认关闭） ──
        if (ImGui.CollapsingHeader("Mini 窗口按钮颜色"))
        {
            ImGui.TextDisabled("自定义三个状态的按钮底色，即时生效无需保存");

            var c1 = _config.BtnColorIdle;
            if (ImGui.ColorEdit4("空闲 (跟随)", ref c1, ImGuiColorEditFlags.AlphaPreview))
                _config.BtnColorIdle = c1;

            var c2 = _config.BtnColorFollowing;
            if (ImGui.ColorEdit4("跟随中 (暂停)", ref c2, ImGuiColorEditFlags.AlphaPreview))
                _config.BtnColorFollowing = c2;

            var c3 = _config.BtnColorPaused;
            if (ImGui.ColorEdit4("暂停 (继续)", ref c3, ImGuiColorEditFlags.AlphaPreview))
                _config.BtnColorPaused = c3;

            if (ImGui.Button("恢复默认颜色"))
            {
                _config.BtnColorIdle = new System.Numerics.Vector4(0.45f, 0.45f, 0.45f, 1f);
                _config.BtnColorFollowing = new System.Numerics.Vector4(0.20f, 0.80f, 0.30f, 1f);
                _config.BtnColorPaused = new System.Numerics.Vector4(1.00f, 0.70f, 0.10f, 1f);
            }
            ImGui.SameLine();
            if (ImGui.Button("保存颜色")) { _onSave(); }
        }

        ImGui.Separator();
        if (ImGui.Button("保存全部")) { _onSave(); _onCommandReload(); }
        ImGui.EndChild();
    }

    /// <summary>
    /// 循环插件命令区：预设下拉 + 两个可编辑输入框 + 测试发送。
    ///
    /// 预设只往输入框里填文本，不写入配置身份 —— 用户填/改完仍然是普通的字符串配置，
    /// 所以「选中预设」和「手动输入」不存在两套数据，也不会有同步问题。
    /// </summary>
    private void DrawLoopCommandSection()
    {
        // 首次展开时按当前配置反查匹配的预设，让用户一眼看出自己在用哪套
        if (_presetIndex < 0)
            _presetIndex = LoopPresets.MatchIndex(_config.PauseCommand, _config.ResumeCommand);

        var names = LoopPresets.All.Select(p => p.Name).ToArray();
        if (ImGui.Combo("预设##loopPreset", ref _presetIndex, names, names.Length))
            _presetHint = "";   // 只改选择，不立刻覆盖用户输入

        ImGui.SameLine();
        var canApply = _presetIndex > 0;
        ImGui.BeginDisabled(!canApply);
        if (ImGui.Button("填入"))
        {
            var preset = LoopPresets.All[_presetIndex];
            if (preset.Pause != null) _config.PauseCommand = preset.Pause;
            // Resume 为 null 表示"恢复留空"，这与"不覆盖"语义冲突，所以显式清空
            _config.ResumeCommand = preset.Resume;
            _presetHint = preset.Note;
        }
        ImGui.EndDisabled();

        if (_presetIndex == 0)
            ImGui.TextDisabled("自定义：两个输入框完全由你填写，不做任何改动");
        else if (!string.IsNullOrEmpty(_presetHint))
            ImGui.TextDisabled(_presetHint);

        ImGui.Separator();

        var s = _config.PauseCommand ?? "";
        if (ImGui.InputText("暂停命令##pc", ref s, 128))
        {
            _config.PauseCommand = string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            _presetIndex = LoopPresets.MatchIndex(_config.PauseCommand, _config.ResumeCommand);
        }

        s = _config.ResumeCommand ?? "";
        if (ImGui.InputText("恢复命令##rc", ref s, 128))
        {
            _config.ResumeCommand = string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            _presetIndex = LoopPresets.MatchIndex(_config.PauseCommand, _config.ResumeCommand);
        }

        ImGui.TextDisabled("改完直接生效，无需点「保存全部」");

        // ── 测试发送：立即真实执行一次，用于当场验证命令对不对 ──
        // 注意先 SetCommands 同步编辑器里的最新文本，否则测的是上次保存的旧命令
        var loop = _getLoopController?.Invoke();
        ImGui.Separator();
        loop?.SetCommands(_config.PauseCommand, _config.ResumeCommand);   // 内部已做变更检测

        ImGui.BeginDisabled(loop == null || !loop.IsConfigured);
        if (ImGui.Button("测试 暂停"))
        {
            loop?.SendPause();
            Log.Notice($"[强效跟随] 测试发送暂停命令: {_config.PauseCommand}");
        }
        ImGui.SameLine();
        if (ImGui.Button("测试 恢复"))
        {
            loop?.SendResume();
            Log.Notice($"[强效跟随] 测试发送恢复命令: {_config.ResumeCommand ?? "(未填，回退发暂停命令)"}");
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(loop == null ? "（IPC 未就绪）"
            : loop.IsConfigured ? "点一下立即真实发送，不是预览" : "请先填写暂停命令");
    }

    private static void DrawDragRow(string label, float value, float speed, float min, float max,
        Action<float> onSet, string tooltip)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(tooltip))
            ImGui.SetTooltip(tooltip);
        ImGui.TableNextColumn();
        var v = value;
        var id = "##dr" + label.Replace(" ", "");
        if (ImGui.DragFloat(id, ref v, speed, min, max, "%.2f"))
            onSet(Math.Clamp(v, min, max));
    }

    private void ResetDistanceDefaults()
    {
        _config.CombatEnterRange = 10f;
        _config.CombatExitRange = 30f;
        _config.NonCombatEnterRange = 5f;
        _config.NonCombatExitRange = 8f;
        _config.ScanInterval = 1f;
        _config.SprintThreshold = 20f;
        _config.MoveThreshold = 5f;
        _config.BossScanRange = 40f;
        _config.BossStopMelee = 2f;
        _config.BossStopRanged = 10f;
    }

    private void DrawHotkeySelector(string label, ref int keyValue, Action<int> onSet)
    {
        var ck = (Dalamud.Game.ClientState.Keys.VirtualKey)keyValue;
        var bl = _waitingForKey ? "按下按键... (ESC 取消)" : ck == Dalamud.Game.ClientState.Keys.VirtualKey.NO_KEY ? "未设置 (点击绑定)" : $"{ck}";

        // 点击总是进入绑定状态（不再 toggle，避免卡在错误状态）
        if (ImGui.Button(bl))
        {
            _waitingForKey = true;
            _hotkeyButtonLabel = label;
            Array.Clear(_prevKeyDown, 0, _prevKeyDown.Length); // 清历史，避免误判已按住的键
        }

        if (_waitingForKey && _hotkeyButtonLabel == label)
        {
            // 用 IKeyState 真实按键状态做上升沿检测（不受 ImGui 焦点限制，游戏焦点下也能捕获）
            if (_getKeyState != null)
            {
                // ESC 取消
                if (_getKeyState(Dalamud.Game.ClientState.Keys.VirtualKey.ESCAPE) && !_prevKeyDown[(int)Dalamud.Game.ClientState.Keys.VirtualKey.ESCAPE])
                {
                    _waitingForKey = false;
                    return;
                }

                foreach (var vk in Enum.GetValues<Dalamud.Game.ClientState.Keys.VirtualKey>())
                {
                    if (vk == Dalamud.Game.ClientState.Keys.VirtualKey.NO_KEY
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.CONTROL
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.MENU
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.SHIFT) continue;
                    var idx = (int)vk;
                    if (idx < 0 || idx >= _prevKeyDown.Length) continue;
                    if (_getKeyState(vk) && !_prevKeyDown[idx])
                    {
                        keyValue = idx;       // 立即刷新按钮显示
                        onSet(idx);
                        _waitingForKey = false;
                        return;
                    }
                }
            }
            else
            {
                // 回退：ImGui IO 检测（无 IKeyState 注入时）
                if (ImGui.IsKeyPressed(ImGuiKey.Escape)) { _waitingForKey = false; return; }
                foreach (var vk in Enum.GetValues<Dalamud.Game.ClientState.Keys.VirtualKey>())
                {
                    if (vk == Dalamud.Game.ClientState.Keys.VirtualKey.NO_KEY
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.CONTROL
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.MENU
                        || vk == Dalamud.Game.ClientState.Keys.VirtualKey.SHIFT) continue;
                    if (ImGui.IsKeyPressed((ImGuiKey)vk))
                    {
                        keyValue = (int)vk;
                        onSet((int)vk);
                        _waitingForKey = false;
                        return;
                    }
                }
            }
        }

        // 记录本帧按键状态，用于下一帧上升沿检测
        if (_waitingForKey && _getKeyState != null)
        {
            foreach (var vk in Enum.GetValues<Dalamud.Game.ClientState.Keys.VirtualKey>())
            {
                var idx = (int)vk;
                if (idx >= 0 && idx < _prevKeyDown.Length)
                    _prevKeyDown[idx] = _getKeyState(vk);
            }
        }
    }

    // ════════════ 页: 使用说明 ════════════

    private void DrawHelpTab()
    {
        ImGui.BeginChild("##help", new Vector2(0, 0), false);

        if (ImGui.CollapsingHeader("快速上手", ImGuiTreeNodeFlags.DefaultOpen))
        {
            DrawCmd("/ftar", "选中一个队友，输入此命令即开始跟随");
            DrawCmd("/ff", "切换跟随开/关");
            DrawCmd("F8", "紧急停止（可在设置页改绑）");
            DrawCmd("/fdbg", "打开设置窗口");
            ImGui.Spacing();
            ImGui.TextWrapped("迷你窗口默认显示在屏幕上，点击「跟随」开始，「暂停」停止，右键弹出快捷菜单。什么都不用设置，装好就能用。");
        }

        if (ImGui.CollapsingHeader("插件自动做的事（核心机制）"))
        {
            ImGui.TextWrapped("跟随中目标走远 → 暂停循环插件 → 寻路插件（Navex / vnavmesh）追过去");
            ImGui.TextWrapped("接近目标进入战斗区 → 暂停跟随，恢复循环插件 → BossMod 接管");
            ImGui.TextWrapped("脱战 → 恢复跟随，暂停循环插件 → 继续跟人");
            ImGui.Spacing();
            ImGui.BulletText("进入战斗区（≤10y）停跟，离开战斗区（>30y）恢复，0.5 秒扫描一次坐标");
            ImGui.BulletText("设置目标后 2 秒内不触发暂停（启动保护），Boss 战中不恢复跟随");
            ImGui.BulletText("疾跑自动开（目标 > 20y 或目标在跑时），也可设无脑疾跑/仅战斗/坐骑模式");
        }

        if (ImGui.CollapsingHeader("常见问题"))
        {
            ImGui.BulletText("跟了不走？检查寻路插件（Navex / vnavmesh）是否启用、导航数据是否已加载，查看指令日志");
            ImGui.BulletText("循环不自动停？默认支持 RSR，AEAssist 请在设置页填暂停命令 /aestop，恢复留空");
            ImGui.BulletText("换目标？/ft <新名字> 或 /ft 清除目标后重新选");
            ImGui.BulletText("提示 >30y？暂停恢复时目标必须在 30y 内，靠近后再试");
            ImGui.BulletText("迷你窗口不见了？卫月图标 → 插件 → 强效跟随 → 显示迷你窗口");
        }

        if (ImGui.CollapsingHeader("旗标操作（MiniWindow 折叠区）"))
        {
            ImGui.TextWrapped("MiniWindow 默认折叠，展开后显示旗标坐标和三个按钮：");
            ImGui.BulletText("步行至flag — 地面寻路走到旗标位置");
            ImGui.BulletText("飞行至flag — 自动上坐骑（陆行鸟）后飞行到旗标，上坐骑失败自动改步行");
            ImGui.BulletText("停止移动 — 停止寻路移动");
            ImGui.Spacing();
            ImGui.TextWrapped("📡 跨区域自动传送：如果旗标在当前区域以外，插件会自动找到最近的水晶传送过去，到达后上坐骑飞往旗标。");
        }

        ImGui.EndChild();
    }

    private static void DrawCmd(string cmd, string desc)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(0.2f, 0.8f, 0.2f, 1));
        ImGui.TextUnformatted("  " + cmd);
        ImGui.PopStyleColor();
        ImGui.SameLine();
        ImGui.TextUnformatted(" — " + desc);
    }

    // ════════════ 页: 地图黑名单 ════════════
    private string _newMapId = "";
    private void DrawBlacklistTab()
    {
        ImGui.BeginChild("##bl", new Vector2(0, 0), false);
        var tid = _getTerritory();
        ImGui.TextUnformatted(tid != null ? $"当前地图ID: {tid.Value}" : "当前地图ID: 无法获取");
        ImGui.Separator();
        ImGui.TextUnformatted("黑名单中的地图不会触发跟随，多个ID用逗号分隔");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(200);
        ImGui.InputText("地图ID", ref _newMapId, 64);
        ImGui.SameLine();
        if (ImGui.Button("添加"))
        {
            foreach (var part in _newMapId.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ushort.TryParse(part.Trim(), out var id) && !_config.BlacklistedMaps.Contains(id))
                    _config.BlacklistedMaps.Add(id);
            }
            _newMapId = ""; _onSave();
        }
        ImGui.SameLine();
        if (ImGui.Button("保存")) _onSave();
        ImGui.Separator();
        int toRemove = -1;
        if (_config.BlacklistedMaps.Count == 0)
            ImGui.TextUnformatted("（无）");
        else for (int i = 0; i < _config.BlacklistedMaps.Count; i++)
        {
            ImGui.TextUnformatted($"  {_config.BlacklistedMaps[i]}");
            ImGui.SameLine();
            if (ImGui.SmallButton($"X##b{i}")) toRemove = i;
        }
        if (toRemove >= 0) { _config.BlacklistedMaps.RemoveAt(toRemove); _onSave(); }
        ImGui.EndChild();
    }


}

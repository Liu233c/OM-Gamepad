using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace OmGamepad;

public enum PhysicalInput
{
    ZoomUp,
    ZoomDown,
    Record,
    Switch,
    Trigger
}

/// <summary>
/// 封装 ViGEmBus 虚拟 Xbox 360 手柄，支持动态自定义键位映射与按物理源状态聚合。
/// </summary>
public sealed class VirtualGamepadBridge : IDisposable
{
    private readonly object _lock = new();
    private ViGEmClient? _client;
    private IXbox360Controller? _controller;

    private readonly Dictionary<PhysicalInput, (GamepadTarget Target, bool Pressed)> _activeSources = new();
    private readonly Dictionary<PhysicalInput, Timer> _releaseTimers = new();
    private readonly Dictionary<PhysicalInput, long> _downTicks = new();

    public bool IsReady { get; private set; }
    public string? UnavailableReason { get; private set; }

    public VirtualGamepadBridge()
    {
        try
        {
            _client = new ViGEmClient();
            _controller = _client.CreateXbox360Controller();
            _controller.AutoSubmitReport = false;
            _controller.Connect();
            IsReady = true;
        }
        catch (VigemBusNotFoundException)
        {
            UnavailableReason = "未检测到 ViGEmBus 驱动，当前以纯蓝牙监听模式运行。";
            CleanupClient();
        }
        catch (Exception ex)
        {
            UnavailableReason = $"ViGEmBus 初始化失败（{ex.GetType().Name}: {ex.Message}），当前以纯蓝牙监听模式运行。";
            CleanupClient();
        }
    }

    /// <summary>
    /// 设置某物理输入源的按住状态，自动聚合相同 Xbox 目标防止冲突。
    /// </summary>
    public void SetInput(PhysicalInput source, GamepadTarget target, bool pressed)
    {
        lock (_lock)
        {
            if (_controller == null) return;
            CancelTimerLocked(source);
            ApplySourceStateLocked(source, target, pressed);
        }
    }

    /// <summary>
    /// 短按脉冲（如录制键单击）。
    /// </summary>
    public void PulseInput(PhysicalInput source, GamepadTarget target, int holdMs = 80)
    {
        lock (_lock)
        {
            if (_controller == null || target == GamepadTarget.None) return;
            CancelTimerLocked(source);
            ApplySourceStateLocked(source, target, true);

            _releaseTimers[source] = new Timer(_ =>
            {
                lock (_lock)
                {
                    if (_controller == null) return;
                    ApplySourceStateLocked(source, target, false);
                }
            }, null, holdMs, Timeout.Infinite);
        }
    }

    /// <summary>
    /// 带最小脉宽保底的按住状态（如切换键，防止极短单帧脉冲被游戏漏检）。
    /// </summary>
    public void SetInputMinHold(PhysicalInput source, GamepadTarget target, bool pressed, int minHoldMs = 80)
    {
        lock (_lock)
        {
            if (_controller == null || target == GamepadTarget.None) return;
            if (pressed)
            {
                CancelTimerLocked(source);
                _downTicks[source] = Environment.TickCount64;
                ApplySourceStateLocked(source, target, true);
            }
            else
            {
                long elapsed = _downTicks.TryGetValue(source, out long down)
                    ? Environment.TickCount64 - down
                    : minHoldMs;
                int remain = (int)(minHoldMs - elapsed);
                if (remain <= 0)
                {
                    CancelTimerLocked(source);
                    ApplySourceStateLocked(source, target, false);
                }
                else
                {
                    CancelTimerLocked(source);
                    _releaseTimers[source] = new Timer(_ =>
                    {
                        lock (_lock)
                        {
                            if (_controller == null) return;
                            ApplySourceStateLocked(source, target, false);
                        }
                    }, null, remain, Timeout.Infinite);
                }
            }
        }
    }

    /// <summary>
    /// 将 DJI 摇杆原始量程 (-660..+660) 映射为指定的 Xbox 左/右摇杆 (-32768..+32767)。
    /// </summary>
    public void SetStickFromDji(StickTarget stick, short rawX, short rawY, int deadzone = 8)
    {
        short x = ScaleDjiAxis(rawX, deadzone);
        short y = ScaleDjiAxis(rawY, deadzone);
        lock (_lock)
        {
            if (_controller == null) return;
            if (stick == StickTarget.LeftStick)
            {
                _controller.SetAxisValue(Xbox360Axis.LeftThumbX, x);
                _controller.SetAxisValue(Xbox360Axis.LeftThumbY, y);
                _controller.SubmitReport();
            }
            else if (stick == StickTarget.RightStick)
            {
                _controller.SetAxisValue(Xbox360Axis.RightThumbX, x);
                _controller.SetAxisValue(Xbox360Axis.RightThumbY, y);
                _controller.SubmitReport();
            }
        }
    }

    private static short ScaleDjiAxis(short raw, int deadzone)
    {
        if (Math.Abs((int)raw) <= deadzone) return 0;
        double norm = Math.Clamp(raw / 660.0, -1.0, 1.0);
        int scaled = norm >= 0
            ? (int)Math.Round(norm * short.MaxValue)
            : (int)Math.Round(norm * 32768.0);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    private void ApplySourceStateLocked(PhysicalInput source, GamepadTarget target, bool pressed)
    {
        GamepadTarget prevTarget = _activeSources.TryGetValue(source, out var prev) ? prev.Target : GamepadTarget.None;
        if (pressed && target != GamepadTarget.None)
            _activeSources[source] = (target, true);
        else
            _activeSources.Remove(source);

        if (prevTarget != GamepadTarget.None && prevTarget != target)
            SyncTargetLocked(prevTarget);
        if (target != GamepadTarget.None)
            SyncTargetLocked(target);

        _controller?.SubmitReport();
    }

    private void SyncTargetLocked(GamepadTarget target)
    {
        if (_controller == null || target == GamepadTarget.None) return;

        bool isDown = false;
        foreach (var kv in _activeSources)
        {
            if (kv.Value.Pressed && kv.Value.Target == target)
            {
                isDown = true;
                break;
            }
        }

        switch (target)
        {
            case GamepadTarget.LT:
                _controller.SetSliderValue(Xbox360Slider.LeftTrigger, isDown ? byte.MaxValue : byte.MinValue);
                break;
            case GamepadTarget.RT:
                _controller.SetSliderValue(Xbox360Slider.RightTrigger, isDown ? byte.MaxValue : byte.MinValue);
                break;
            case GamepadTarget.A: _controller.SetButtonState(Xbox360Button.A, isDown); break;
            case GamepadTarget.B: _controller.SetButtonState(Xbox360Button.B, isDown); break;
            case GamepadTarget.X: _controller.SetButtonState(Xbox360Button.X, isDown); break;
            case GamepadTarget.Y: _controller.SetButtonState(Xbox360Button.Y, isDown); break;
            case GamepadTarget.LB: _controller.SetButtonState(Xbox360Button.LeftShoulder, isDown); break;
            case GamepadTarget.RB: _controller.SetButtonState(Xbox360Button.RightShoulder, isDown); break;
            case GamepadTarget.Up: _controller.SetButtonState(Xbox360Button.Up, isDown); break;
            case GamepadTarget.Down: _controller.SetButtonState(Xbox360Button.Down, isDown); break;
            case GamepadTarget.Left: _controller.SetButtonState(Xbox360Button.Left, isDown); break;
            case GamepadTarget.Right: _controller.SetButtonState(Xbox360Button.Right, isDown); break;
            case GamepadTarget.Back: _controller.SetButtonState(Xbox360Button.Back, isDown); break;
            case GamepadTarget.Start: _controller.SetButtonState(Xbox360Button.Start, isDown); break;
            case GamepadTarget.LS: _controller.SetButtonState(Xbox360Button.LeftThumb, isDown); break;
            case GamepadTarget.RS: _controller.SetButtonState(Xbox360Button.RightThumb, isDown); break;
        }
    }

    private void CancelTimerLocked(PhysicalInput source)
    {
        if (_releaseTimers.Remove(source, out var t))
            t.Dispose();
    }

    public void ResetAll()
    {
        lock (_lock)
        {
            foreach (var t in _releaseTimers.Values) t.Dispose();
            _releaseTimers.Clear();
            _activeSources.Clear();
            _downTicks.Clear();
            if (_controller == null) return;
            _controller.ResetReport();
            _controller.SubmitReport();
        }
    }

    private void CleanupClient()
    {
        try { _controller?.Disconnect(); } catch { }
        _controller = null;
        try { _client?.Dispose(); } catch { }
        _client = null;
        IsReady = false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var t in _releaseTimers.Values) t.Dispose();
            _releaseTimers.Clear();
            _activeSources.Clear();
            CleanupClient();
        }
    }
}

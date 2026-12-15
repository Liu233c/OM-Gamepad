using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using OmGamepad;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;
Console.Title = "OM-Gamepad · Osmo Mobile Xbox 360 虚拟手柄";

string configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmGamepad");
string lastDeviceFile = Path.Combine(configDir, "last_device.txt");
string keymapFile = Path.Combine(configDir, "keymap.ini");

var keyMap = KeyMappingConfig.Load(keymapFile);

Console.WriteLine("============================================================");
Console.WriteLine("       OM-Gamepad · Osmo Mobile 虚拟游戏手柄");
Console.WriteLine("============================================================");

using var gamepad = new VirtualGamepadBridge();
if (gamepad.IsReady)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine("[手柄] Xbox 360 虚拟手柄已创建就绪（可在 Win+R -> joy.cpl 测试）");
    Console.ResetColor();
}
else
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"[手柄] {gamepad.UnavailableReason}");
    Console.WriteLine("[手柄] ViGEmBus 驱动下载：https://github.com/nefarius/ViGEmBus/releases");
    Console.ResetColor();
}

void PrintKeyMappingSummary()
{
    Console.WriteLine();
    Console.WriteLine("当前按键映射：");
    Console.WriteLine($"  · 物理摇杆 X/Y   -> {KeyMappingConfig.FormatStick(keyMap.Joystick)}");
    Console.WriteLine($"  · 变焦滑杆·上推  -> {KeyMappingConfig.FormatTarget(keyMap.ZoomUp)}（推住保持）");
    Console.WriteLine($"  · 变焦滑杆·下推  -> {KeyMappingConfig.FormatTarget(keyMap.ZoomDown)}（推住保持）");
    Console.WriteLine($"  · 拍摄/录制键    -> {KeyMappingConfig.FormatTarget(keyMap.Record)}（单击/长按）");
    Console.WriteLine($"  · 切换键         -> {KeyMappingConfig.FormatTarget(keyMap.Switch)}（点按）");
    Console.WriteLine($"  · 后部扳机       -> {KeyMappingConfig.FormatTarget(keyMap.Trigger)}（按住保持）");
    Console.WriteLine();
    Console.WriteLine("快捷键：");
    Console.WriteLine("  [K] 自定义按键映射  [S] 电机休眠/唤醒  [I] 查看状态  [T] 自检当前映射");
    Console.WriteLine("  [D] 开关差分抓包    [V] 开关摇杆日志   [C] 重置基准  [R] 扫描重连  [Q] 退出");
    Console.WriteLine();
}

PrintKeyMappingSummary();

await using var ble = new BleGimbalTransport();

bool diffSnifferEnabled = false;
bool joyLogEnabled = false;
bool motorsEnabled = true;
bool isExiting = false;
bool inMenu = false;
DumlProtocol.Attitude? lastAttitude = null;
DumlProtocol.Battery? lastBattery = null;
short lastJoyX = 0, lastJoyY = 0;
long lastJoyLogTick = 0;
ulong lastConnectedAddress = 0;
string lastConnectedName = string.Empty;
var lastPayloads = new ConcurrentDictionary<(byte CmdSet, byte CmdId), byte[]>();
var consoleLock = new object();
var logChannel = Channel.CreateBounded<(string Text, ConsoleColor? Color)>(new BoundedChannelOptions(256)
{
    FullMode = BoundedChannelFullMode.DropOldest,
    SingleReader = true
});
_ = Task.Run(async () =>
{
    await foreach (var item in logChannel.Reader.ReadAllAsync())
    {
        if (inMenu) continue;
        lock (consoleLock)
        {
            if (item.Color.HasValue) Console.ForegroundColor = item.Color.Value;
            Console.WriteLine(item.Text);
            if (item.Color.HasValue) Console.ResetColor();
        }
    }
});
var connectGate = new SemaphoreSlim(1, 1);
CancellationTokenSource? reconnectCts = null;

int[] reconnectDelaysSec = [1, 2, 4, 8, 15];

void WriteLineColored(string text, ConsoleColor? color = null)
{
    if (inMenu) return;
    logChannel.Writer.TryWrite(($"[{DateTime.Now:HH:mm:ss.fff}] {text}", color));
}

(ulong Address, string Name)? LoadLastDevice()
{
    try
    {
        if (!File.Exists(lastDeviceFile)) return null;
        string[] lines = File.ReadAllLines(lastDeviceFile);
        if (lines.Length >= 1 && ulong.TryParse(lines[0].Trim(), out ulong addr) && addr != 0)
        {
            string name = lines.Length >= 2 ? lines[1].Trim() : "OMSE";
            return (addr, name);
        }
    }
    catch { }
    return null;
}

void SaveLastDevice(ulong address, string name)
{
    try
    {
        Directory.CreateDirectory(configDir);
        File.WriteAllLines(lastDeviceFile, [address.ToString(), name]);
    }
    catch { }
}

void CancelAutoReconnect()
{
    var cts = Interlocked.Exchange(ref reconnectCts, null);
    if (cts != null)
    {
        cts.Cancel();
        cts.Dispose();
    }
}

ble.Log += msg => WriteLineColored($"[蓝牙] {msg}", ConsoleColor.Cyan);

ble.Disconnected += () =>
{
    gamepad.ResetAll();
    if (isExiting || lastConnectedAddress == 0) return;

    WriteLineColored("[蓝牙] 连接已断开，启动快速自动重连…", ConsoleColor.Yellow);
    StartAutoReconnectLoop(lastConnectedAddress, lastConnectedName);
};

ble.AttitudeReceived += att => lastAttitude = att;
ble.BatteryReceived += bat => lastBattery = bat;

ble.JoystickChanged += (rawX, rawY) =>
{
    lastJoyX = rawX;
    lastJoyY = rawY;
    if (inMenu) return;
    gamepad.SetStickFromDji(keyMap.Joystick, rawX, rawY);

    if (joyLogEnabled)
    {
        long now = Environment.TickCount64;
        if ((rawX == 0 && rawY == 0) || now - lastJoyLogTick >= 100)
        {
            lastJoyLogTick = now;
            WriteLineColored($"[映射] 摇杆 -> {KeyMappingConfig.FormatStick(keyMap.Joystick)} X={rawX,4}  Y={rawY,4}", ConsoleColor.DarkGreen);
        }
    }
};

ble.ShootButtonPressed += () =>
{
    if (inMenu) return;
    var target = keyMap.Record;
    gamepad.PulseInput(PhysicalInput.Record, target);
    WriteLineColored($"[映射] 录制键 -> {KeyMappingConfig.FormatTarget(target)}（短按）", ConsoleColor.Green);
};

ble.ShootButtonHeldChanged += pressed =>
{
    if (inMenu) return;
    var target = keyMap.Record;
    gamepad.SetInput(PhysicalInput.Record, target, pressed);
    WriteLineColored($"[映射] 录制键 -> {KeyMappingConfig.FormatTarget(target)}（{(pressed ? "长按按下" : "长按松开")}）", ConsoleColor.Green);
};

ble.UnknownShootFrame += payload =>
{
    WriteLineColored($"[提示] 收到未知录制键帧 02/7C：{FormatHex(payload)}", ConsoleColor.Yellow);
};

ble.SwitchButtonChanged += pressed =>
{
    if (inMenu) return;
    var target = keyMap.Switch;
    gamepad.SetInputMinHold(PhysicalInput.Switch, target, pressed);
    WriteLineColored($"[映射] 切换键 -> {KeyMappingConfig.FormatTarget(target)}（{(pressed ? "按下" : "松开")}）", ConsoleColor.Green);
};

ble.RearTriggerChanged += pressed =>
{
    if (inMenu) return;
    var target = keyMap.Trigger;
    gamepad.SetInput(PhysicalInput.Trigger, target, pressed);
    WriteLineColored($"[映射] 后部扳机 -> {KeyMappingConfig.FormatTarget(target)}（{(pressed ? "按下" : "松开")}）", ConsoleColor.Green);
};

ble.ZoomSliderChanged += (dir, active) =>
{
    if (inMenu) return;
    if (dir > 0)
    {
        var target = keyMap.ZoomUp;
        gamepad.SetInput(PhysicalInput.ZoomUp, target, active);
        WriteLineColored($"[映射] 变焦滑杆（上推）-> {KeyMappingConfig.FormatTarget(target)}（{(active ? "按下" : "松开")}）", ConsoleColor.Green);
    }
    else
    {
        var target = keyMap.ZoomDown;
        gamepad.SetInput(PhysicalInput.ZoomDown, target, active);
        WriteLineColored($"[映射] 变焦滑杆（下推）-> {KeyMappingConfig.FormatTarget(target)}（{(active ? "按下" : "松开")}）", ConsoleColor.Green);
    }
};

// 智能字节差分抓包器（按 [D] 开关；对高频 04/05 仅监控状态标志位 bytes[6..11]，屏蔽电量 05/06）
ble.FrameReceived += frame =>
{
    if (!diffSnifferEnabled || inMenu) return;
    if (frame.CmdSet == 0x05 && frame.CmdId == 0x06) return;

    byte[] curr;
    string tag;
    if (frame.CmdSet == 0x04 && frame.CmdId == 0x05)
    {
        if (frame.Payload.Length < 12) return;
        curr = frame.Payload[6..12];
        tag = "04/05[6..11]";
    }
    else
    {
        curr = frame.Payload;
        tag = $"{frame.CmdSet:X2}/{frame.CmdId:X2}";
    }

    var key = (frame.CmdSet, frame.CmdId);

    if (!lastPayloads.TryGetValue(key, out byte[]? prev))
    {
        lastPayloads[key] = curr.ToArray();
        WriteLineColored(
            $"[抓包·新帧] {tag} (src={frame.Sender:X2}->dst={frame.Receiver:X2} type={frame.CmdType:X2} len={curr.Length}) | {FormatHex(curr)}",
            ConsoleColor.DarkYellow);
        return;
    }

    if (prev.AsSpan().SequenceEqual(curr)) return;

    var diffSb = new StringBuilder();
    int maxLen = Math.Max(prev.Length, curr.Length);
    for (int i = 0; i < maxLen; i++)
    {
        string oldStr = i < prev.Length ? $"{prev[i]:X2}" : "--";
        string newStr = i < curr.Length ? $"{curr[i]:X2}" : "--";
        if (oldStr != newStr)
        {
            if (diffSb.Length > 0) diffSb.Append(' ');
            int idx = (frame.CmdSet == 0x04 && frame.CmdId == 0x05) ? i + 6 : i;
            diffSb.Append($"[{idx}]:{oldStr}->{newStr}");
        }
    }

    lastPayloads[key] = curr.ToArray();
    WriteLineColored(
        $"[抓包·变化] {tag} len={curr.Length} | {diffSb} | hex: {FormatHex(curr)}",
        ConsoleColor.Magenta);
};

void RunKeyMappingMenu()
{
    inMenu = true;
    gamepad.ResetAll();

    lock (consoleLock)
    {
        while (true)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("================ 自定义按键映射 ================");
            Console.ResetColor();
            Console.WriteLine($"  [1] 物理摇杆 X/Y   当前：{KeyMappingConfig.FormatStick(keyMap.Joystick)}");
            Console.WriteLine($"  [2] 变焦滑杆·上推  当前：{KeyMappingConfig.FormatTarget(keyMap.ZoomUp)}");
            Console.WriteLine($"  [3] 变焦滑杆·下推  当前：{KeyMappingConfig.FormatTarget(keyMap.ZoomDown)}");
            Console.WriteLine($"  [4] 拍摄/录制键    当前：{KeyMappingConfig.FormatTarget(keyMap.Record)}");
            Console.WriteLine($"  [5] 切换键         当前：{KeyMappingConfig.FormatTarget(keyMap.Switch)}");
            Console.WriteLine($"  [6] 后部扳机       当前：{KeyMappingConfig.FormatTarget(keyMap.Trigger)}");
            Console.WriteLine("  [R] 恢复默认映射   [0] 保存并返回");
            Console.Write("请选择要修改的编号：");

            string? choice = Console.ReadLine()?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(choice) || choice == "0" || choice == "Q")
            {
                keyMap.Save(keymapFile);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"已保存映射到：{keymapFile}");
                Console.ResetColor();
                break;
            }

            if (choice == "R")
            {
                keyMap.ResetToDefault();
                keyMap.Save(keymapFile);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("已恢复默认映射并保存。");
                Console.ResetColor();
                continue;
            }

            if (choice == "1")
            {
                Console.Write("请输入摇杆目标（Left / Right / None，直接回车取消）：");
                string? val = Console.ReadLine();
                if (!string.IsNullOrWhiteSpace(val) && KeyMappingConfig.TryParseStick(val, out var st))
                {
                    keyMap.Joystick = st;
                    keyMap.Save(keymapFile);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"已更新：物理摇杆 -> {KeyMappingConfig.FormatStick(st)}");
                    Console.ResetColor();
                }
                else if (!string.IsNullOrWhiteSpace(val))
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("无法识别，请输入 Left / Right / None。");
                    Console.ResetColor();
                }
                continue;
            }

            if (choice is "2" or "3" or "4" or "5" or "6")
            {
                Console.WriteLine("可选目标：A, B, X, Y, LB, RB, LT, RT, Up, Down, Left, Right, Back, Start, LS, RS, None");
                Console.Write("请输入目标按键（直接回车取消）：");
                string? val = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(val)) continue;

                if (!KeyMappingConfig.TryParseTarget(val, out var target))
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"无法识别目标按键“{val}”，请从上方列表选择。");
                    Console.ResetColor();
                    continue;
                }

                string label = choice switch
                {
                    "2" => "变焦滑杆·上推",
                    "3" => "变焦滑杆·下推",
                    "4" => "拍摄/录制键",
                    "5" => "切换键",
                    _ => "后部扳机"
                };

                switch (choice)
                {
                    case "2": keyMap.ZoomUp = target; break;
                    case "3": keyMap.ZoomDown = target; break;
                    case "4": keyMap.Record = target; break;
                    case "5": keyMap.Switch = target; break;
                    case "6": keyMap.Trigger = target; break;
                }

                keyMap.Save(keymapFile);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"已更新：{label} -> {KeyMappingConfig.FormatTarget(target)}");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("无效选项，请输入 1-6、R 或 0。");
                Console.ResetColor();
            }
        }

        PrintKeyMappingSummary();
    }

    inMenu = false;
}

async Task<bool> TryDirectConnectAsync(ulong address, string name, int timeoutMs = 5000, CancellationToken ct = default)
{
    await connectGate.WaitAsync(ct);
    try
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        lastPayloads.Clear();
        await ble.ConnectAsync(address, timeoutCts.Token);
        lastConnectedAddress = address;
        lastConnectedName = string.IsNullOrWhiteSpace(ble.DeviceName) ? name : ble.DeviceName!;
        SaveLastDevice(lastConnectedAddress, lastConnectedName);
        return true;
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        WriteLineColored($"[蓝牙] 直连 {name} 超时。", ConsoleColor.Yellow);
        await ble.DisconnectAsync();
        return false;
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
        WriteLineColored($"[蓝牙] 直连 {name} 失败：{ex.Message}", ConsoleColor.Yellow);
        await ble.DisconnectAsync();
        return false;
    }
    finally
    {
        connectGate.Release();
    }
}

void StartAutoReconnectLoop(ulong address, string name)
{
    CancelAutoReconnect();
    var cts = new CancellationTokenSource();
    reconnectCts = cts;
    var token = cts.Token;

    _ = Task.Run(async () =>
    {
        for (int attempt = 0; attempt < reconnectDelaysSec.Length && !token.IsCancellationRequested; attempt++)
        {
            int delaySec = reconnectDelaysSec[attempt];
            WriteLineColored($"[重连] {delaySec} 秒后自动重连 {name}（第 {attempt + 1}/{reconnectDelaysSec.Length} 次）…", ConsoleColor.Cyan);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySec), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ble.IsConnected) return;
            if (await TryDirectConnectAsync(address, name, timeoutMs: 5000, ct: token))
            {
                WriteLineColored($"[重连] 已快速恢复连接：{lastConnectedName}", ConsoleColor.Green);
                return;
            }
        }

        if (!token.IsCancellationRequested && !ble.IsConnected)
            WriteLineColored("[重连] 自动重连次数已用尽，请确认云台已开机后按 [R] 手动重连。", ConsoleColor.Red);
    }, token);
}

async Task<bool> ScanAndConnectAsync()
{
    CancelAutoReconnect();
    WriteLineColored("[蓝牙] 正在扫描 Osmo Mobile（4 秒）… 请确认设备已开机且未连接手机。", ConsoleColor.Cyan);
    var devices = await ble.ScanAsync(TimeSpan.FromSeconds(4));
    if (devices.Count == 0)
    {
        WriteLineColored("[蓝牙] 未扫描到云台设备，按 [R] 重新扫描。", ConsoleColor.Yellow);
        return false;
    }

    DiscoveredGimbal chosen;
    if (devices.Count == 1)
    {
        chosen = devices[0];
        WriteLineColored($"[蓝牙] 发现云台：{chosen.Name}（{chosen.MacAddress}，信号 {chosen.Rssi} dBm）", ConsoleColor.Cyan);
    }
    else
    {
        inMenu = true;
        lock (consoleLock)
        {
            Console.WriteLine("发现多个设备，请选择：");
            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                Console.WriteLine($"  [{i + 1}] {d.Name}（{d.MacAddress}，信号 {d.Rssi} dBm，云台服务={(d.HasFff0Service ? "是" : "否")}）");
            }
            Console.Write("请输入序号（直接回车默认选 1）：");
        }

        string? line = Console.ReadLine();
        inMenu = false;
        int idx = (int.TryParse(line, out int parsed) && parsed >= 1 && parsed <= devices.Count) ? parsed - 1 : 0;
        chosen = devices[idx];
    }

    return await TryDirectConnectAsync(chosen.Address, chosen.Name, timeoutMs: 8000);
}

// 启动优先尝试快速直连上次云台（跳过 4 秒扫描）
var saved = LoadLastDevice();
if (saved.HasValue)
{
    WriteLineColored($"[蓝牙] 检测到上次连接的云台：{saved.Value.Name}（{DiscoveredGimbal.FormatMac(saved.Value.Address)}），尝试快速直连…", ConsoleColor.Cyan);
    bool ok = await TryDirectConnectAsync(saved.Value.Address, saved.Value.Name, timeoutMs: 4500);
    if (!ok)
    {
        WriteLineColored("[蓝牙] 快速直连未响应，转为扫描附近设备…", ConsoleColor.Yellow);
        await ScanAndConnectAsync();
    }
}
else
{
    await ScanAndConnectAsync();
}

while (true)
{
    if (!Console.KeyAvailable)
    {
        await Task.Delay(30);
        continue;
    }

    var key = Console.ReadKey(intercept: true).Key;
    if (key == ConsoleKey.Q)
    {
        isExiting = true;
        CancelAutoReconnect();
        WriteLineColored("正在安全断开并退出…", ConsoleColor.Cyan);
        break;
    }
    else if (key == ConsoleKey.K)
    {
        RunKeyMappingMenu();
    }
    else if (key == ConsoleKey.D)
    {
        diffSnifferEnabled = !diffSnifferEnabled;
        WriteLineColored($"差分抓包：{(diffSnifferEnabled ? "已开启" : "已关闭")}", ConsoleColor.Cyan);
    }
    else if (key == ConsoleKey.V)
    {
        joyLogEnabled = !joyLogEnabled;
        WriteLineColored($"摇杆实时日志：{(joyLogEnabled ? "已开启" : "已关闭")}", ConsoleColor.Cyan);
    }
    else if (key == ConsoleKey.C)
    {
        lastPayloads.Clear();
        WriteLineColored("已重置差分抓包基准。", ConsoleColor.Cyan);
    }
    else if (key == ConsoleKey.S)
    {
        if (!ble.IsConnected)
        {
            WriteLineColored("尚未连接云台。", ConsoleColor.Yellow);
            continue;
        }

        motorsEnabled = !motorsEnabled;
        await ble.SetMotorPowerAsync(motorsEnabled);
        WriteLineColored($"已发送电机控制：{(motorsEnabled ? "唤醒（开启）" : "休眠（关闭）")}", ConsoleColor.Cyan);
    }
    else if (key == ConsoleKey.I)
    {
        string attStr = lastAttitude is { } a
            ? $"偏航={a.Yaw:F1}° 俯仰={a.Pitch:F1}° 横滚={a.Roll:F1}° 模式={a.WorkMode}"
            : "暂无";
        string batStr = lastBattery is { } b
            ? $"{b.Percent}%（{b.VoltageMv / 1000f:F2}V，{b.TempC:F1}°C）"
            : "暂无";
        WriteLineColored(
            $"[状态] 云台={(ble.IsConnected ? ble.DeviceName : "未连接")} | 虚拟手柄={(gamepad.IsReady ? "就绪" : "未启用")} | 摇杆=({lastJoyX},{lastJoyY}) | 电量={batStr} | 姿态={attStr}",
            ConsoleColor.White);
    }
    else if (key == ConsoleKey.T)
    {
        if (!gamepad.IsReady)
        {
            WriteLineColored("[自检] 虚拟手柄未就绪。", ConsoleColor.Yellow);
            continue;
        }
        WriteLineColored("[自检] 依次触发当前映射：滑杆上 -> 滑杆下 -> 录制 -> 切换 -> 扳机（请在 joy.cpl 观察）", ConsoleColor.Cyan);
        (PhysicalInput Src, GamepadTarget Target)[] seq =
        [
            (PhysicalInput.ZoomUp, keyMap.ZoomUp),
            (PhysicalInput.ZoomDown, keyMap.ZoomDown),
            (PhysicalInput.Record, keyMap.Record),
            (PhysicalInput.Switch, keyMap.Switch),
            (PhysicalInput.Trigger, keyMap.Trigger)
        ];
        foreach (var item in seq)
        {
            if (item.Target == GamepadTarget.None) continue;
            gamepad.SetInput(item.Src, item.Target, true);
            await Task.Delay(260);
            gamepad.SetInput(item.Src, item.Target, false);
            await Task.Delay(150);
        }
        WriteLineColored("[自检] 完成。", ConsoleColor.Cyan);
    }
    else if (key == ConsoleKey.R)
    {
        await ScanAndConnectAsync();
    }
}

gamepad.ResetAll();
await ble.DisconnectAsync();

static string FormatHex(byte[] data)
{
    if (data.Length == 0) return "(空)";
    return BitConverter.ToString(data).Replace('-', ' ');
}

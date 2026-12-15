using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace OmGamepad;

public sealed record DiscoveredGimbal(ulong Address, string Name, short Rssi, bool HasFff0Service)
{
    public string MacAddress => FormatMac(Address);

    public static string FormatMac(ulong addr)
    {
        Span<byte> b = stackalloc byte[6];
        for (int i = 0; i < 6; i++)
            b[5 - i] = (byte)((addr >> (i * 8)) & 0xFF);
        return $"{b[0]:X2}:{b[1]:X2}:{b[2]:X2}:{b[3]:X2}:{b[4]:X2}:{b[5]:X2}";
    }
}

/// <summary>
/// Direct WinRT BLE GATT transport for DJI Osmo Mobile SE (service 0xFFF0, notify 0xFFF4, write 0xFFF5).
/// </summary>
public sealed class BleGimbalTransport : IAsyncDisposable
{
    public static readonly Guid ServiceUuid = new("0000fff0-0000-1000-8000-00805f9b34fb");
    public static readonly Guid NotifyCharUuid = new("0000fff4-0000-1000-8000-00805f9b34fb");
    public static readonly Guid WriteCharUuid = new("0000fff5-0000-1000-8000-00805f9b34fb");

    private BluetoothLEDevice? _device;
    private GattDeviceService? _service;
    private GattCharacteristic? _notifyChar;
    private GattCharacteristic? _writeChar;
    private BluetoothLEPreferredConnectionParametersRequest? _connParamsReq;

    private CancellationTokenSource? _keepaliveCts;
    private Task? _keepaliveTask;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly object _rxLock = new();
    private readonly List<byte> _rxBuf = new(1024);
    private int _seq;
    private bool _lastSwitchPressed;
    private bool _lastRearTriggerPressed;
    private bool _hasSeenActiveWorkMode;
    private short _lastJoyX;
    private short _lastJoyY;

    public bool IsConnected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected && _notifyChar != null;
    public string? DeviceName => _device?.Name;
    public ulong DeviceAddress => _device?.BluetoothAddress ?? 0;

    public event Action<DumlProtocol.Frame>? FrameReceived;
    public event Action? ShootButtonPressed;
    public event Action<bool>? ShootButtonHeldChanged;
    public event Action<byte[]>? UnknownShootFrame;
    public event Action<bool>? SwitchButtonChanged;
    public event Action<int, bool>? ZoomSliderChanged;
    public event Action<short, short>? JoystickChanged;
    public event Action<bool>? RearTriggerChanged;
    public event Action<DumlProtocol.Attitude>? AttitudeReceived;
    public event Action<DumlProtocol.Battery>? BatteryReceived;
    public event Action<string>? Log;
    public event Action? Disconnected;

    /// <summary>
    /// Scans nearby BLE advertisements for DJI Osmo Mobile gimbals.
    /// </summary>
    public async Task<List<DiscoveredGimbal>> ScanAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var found = new ConcurrentDictionary<ulong, DiscoveredGimbal>();
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };

        watcher.Received += (_, args) =>
        {
            string name = args.Advertisement.LocalName ?? string.Empty;
            bool hasFff0 = args.Advertisement.ServiceUuids.Contains(ServiceUuid);
            bool nameMatch = name.Contains("OM", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("Osmo", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("DJI", StringComparison.OrdinalIgnoreCase)
                             || name.Contains("HG305", StringComparison.OrdinalIgnoreCase);

            if (!hasFff0 && !nameMatch) return;

            found.AddOrUpdate(
                args.BluetoothAddress,
                addr => new DiscoveredGimbal(addr, string.IsNullOrWhiteSpace(name) ? "(Unknown Osmo Mobile)" : name, args.RawSignalStrengthInDBm, hasFff0),
                (_, prev) => new DiscoveredGimbal(
                    prev.Address,
                    string.IsNullOrWhiteSpace(name) ? prev.Name : name,
                    args.RawSignalStrengthInDBm,
                    prev.HasFff0Service || hasFff0));
        };

        watcher.Start();
        try
        {
            await Task.Delay(duration, ct);
        }
        catch (OperationCanceledException)
        {
            // Return whatever was discovered so far
        }
        finally
        {
            watcher.Stop();
        }

        return found.Values
            .OrderByDescending(d => d.HasFff0Service)
            .ThenByDescending(d => d.Rssi)
            .ToList();
    }

    public async Task ConnectAsync(ulong bluetoothAddress, CancellationToken ct = default)
    {
        await DisconnectAsync();

        Log?.Invoke($"正在连接 {DiscoveredGimbal.FormatMac(bluetoothAddress)}...");
        var device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask(ct);
        if (device == null)
            throw new InvalidOperationException("无法打开蓝牙设备，请确认电脑蓝牙已开启。");

        _device = device;
        _device.ConnectionStatusChanged += OnConnectionStatusChanged;

        // Request lowest connection interval (~11.25-15ms) on supported Windows 11 builds
        try
        {
            _connParamsReq = _device.RequestPreferredConnectionParameters(
                BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
            if (_connParamsReq?.Status == BluetoothLEPreferredConnectionParametersRequestStatus.Success)
                Log?.Invoke("已启用低延迟 BLE 连接参数 (ThroughputOptimized)。");
        }
        catch
        {
            // Ignore on older Windows builds or adapters that do not support parameter negotiation
        }

        var svcResult = await _device.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask(ct);
        if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
            throw new InvalidOperationException($"未找到云台 GATT 服务 0xFFF0（状态：{svcResult.Status}）。");

        _service = svcResult.Services[0];

        var charsResult = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
        if (charsResult.Status != GattCommunicationStatus.Success)
            throw new InvalidOperationException($"无法枚举 0xFFF0 特征值（状态：{charsResult.Status}）。");

        foreach (var ch in charsResult.Characteristics)
        {
            if (ch.Uuid == NotifyCharUuid) _notifyChar = ch;
            else if (ch.Uuid == WriteCharUuid) _writeChar = ch;
        }

        if (_notifyChar == null || _writeChar == null)
            throw new InvalidOperationException("缺少 0xFFF4（通知）或 0xFFF5（写入）特征值。");

        _notifyChar.ValueChanged += OnNotifyValueChanged;
        var cccdStatus = await _notifyChar.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);

        if (cccdStatus != GattCommunicationStatus.Success)
            throw new InvalidOperationException($"开启 0xFFF4 通知失败（状态：{cccdStatus}）。");

        _lastSwitchPressed = false;
        _lastRearTriggerPressed = false;
        _hasSeenActiveWorkMode = false;
        _lastJoyX = 0;
        _lastJoyY = 0;
        lock (_rxLock) _rxBuf.Clear();

        StartKeepaliveLoop();
        Log?.Invoke($"已连接云台：{_device.Name} ({DiscoveredGimbal.FormatMac(bluetoothAddress)})");
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            Log?.Invoke("云台蓝牙连接已断开。");
            Disconnected?.Invoke();
        }
    }

    private void StartKeepaliveLoop()
    {
        _keepaliveCts = new CancellationTokenSource();
        var token = _keepaliveCts.Token;
        _keepaliveTask = Task.Run(async () =>
        {
            byte[] keepalivePayload = [0x02, 0x00];
            // CameraInfo 心跳（与 Android 端一致，让云台进入相机活跃态以实时上报拍摄键/变焦滑杆）
            byte[] camInfoPayload = BuildCameraInfoPayload(41, 73, 1.0f, 4);
            int tick = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await SendDumlAsync(
                        DumlProtocol.AddrApp,
                        DumlProtocol.AddrBleMod,
                        DumlProtocol.CmdPush,
                        0x00,
                        0x00,
                        keepalivePayload,
                        token);

                    tick++;
                    if (tick % 2 == 0)
                    {
                        await SendDumlAsync(
                            DumlProtocol.AddrApp,
                            DumlProtocol.AddrGimbal,
                            DumlProtocol.CmdPush,
                            0xEE,
                            0x02,
                            camInfoPayload,
                            token);
                        await SendDumlAsync(
                            DumlProtocol.AddrApp,
                            DumlProtocol.AddrBleMod,
                            DumlProtocol.CmdPush,
                            0xEE,
                            0x02,
                            camInfoPayload,
                            token);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Transient write error; retry on next tick
                }

                try
                {
                    await Task.Delay(500, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    private static byte[] BuildCameraInfoPayload(byte fovV, byte fovH, float zoom, byte flags)
    {
        var buf = new byte[7];
        buf[0] = fovV;
        buf[1] = fovH;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(2, 4), zoom);
        buf[6] = flags;
        return buf;
    }

    public Task SetMotorPowerAsync(bool enabled, CancellationToken ct = default)
    {
        byte[] payload = [enabled ? (byte)0x01 : (byte)0x00];
        return SendDumlAsync(
            DumlProtocol.AddrApp,
            DumlProtocol.AddrGimbal,
            DumlProtocol.CmdReq,
            0x04,
            0x0D,
            payload,
            ct);
    }

    public Task RecenterAsync(CancellationToken ct = default)
    {
        byte[] payload = [0x01, 0x00];
        return SendDumlAsync(
            DumlProtocol.AddrApp,
            DumlProtocol.AddrGimbal,
            DumlProtocol.CmdReq,
            0x04,
            0x4C,
            payload,
            ct);
    }

    public async Task SendDumlAsync(
        byte sender,
        byte receiver,
        byte cmdType,
        byte cmdSet,
        byte cmdId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        var writeChar = _writeChar;
        if (writeChar == null) return;

        ushort seq = (ushort)(Interlocked.Increment(ref _seq) & 0xFFFF);
        byte[] packet = DumlProtocol.Encode(sender, receiver, seq, cmdType, cmdSet, cmdId, payload.Span);

        await _writeLock.WaitAsync(ct);
        try
        {
            IBuffer buffer = packet.AsBuffer();
            await writeChar.WriteValueAsync(buffer, GattWriteOption.WriteWithoutResponse).AsTask(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void OnNotifyValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        byte[] chunk = args.CharacteristicValue.ToArray();
        if (chunk.Length == 0) return;

        List<DumlProtocol.Frame>? frames = null;
        lock (_rxLock)
        {
            _rxBuf.AddRange(chunk);
            frames = ExtractFramesLocked();
        }

        if (frames == null) return;
        foreach (var frame in frames)
            DispatchFrame(frame);
    }

    private List<DumlProtocol.Frame>? ExtractFramesLocked()
    {
        List<DumlProtocol.Frame>? result = null;
        int offset = 0;

        while (_rxBuf.Count - offset >= DumlProtocol.HeaderLen + 2)
        {
            if (_rxBuf[offset] != DumlProtocol.Magic)
            {
                offset++;
                continue;
            }

            int totalLen = _rxBuf[offset + 1];
            if (totalLen < DumlProtocol.HeaderLen + 2)
            {
                offset++;
                continue;
            }

            Span<byte> hdr3 = [_rxBuf[offset], _rxBuf[offset + 1], _rxBuf[offset + 2]];
            if (DumlProtocol.CalcCrc8(hdr3) != _rxBuf[offset + 3])
            {
                offset++;
                continue;
            }

            if (_rxBuf.Count - offset < totalLen)
                break; // Wait for remaining bytes

            byte[] raw = new byte[totalLen];
            _rxBuf.CopyTo(offset, raw, 0, totalLen);

            ushort expectedCrc16 = (ushort)(raw[totalLen - 2] | (raw[totalLen - 1] << 8));
            if (DumlProtocol.CalcCrc16(raw.AsSpan(0, totalLen - 2)) != expectedCrc16)
            {
                offset++;
                continue;
            }

            int payLen = totalLen - DumlProtocol.HeaderLen - 2;
            byte[] payload = new byte[payLen];
            if (payLen > 0)
                Array.Copy(raw, DumlProtocol.HeaderLen, payload, 0, payLen);

            var frame = new DumlProtocol.Frame(
                Sender: raw[4],
                Receiver: raw[5],
                Seq: (ushort)(raw[6] | (raw[7] << 8)),
                CmdType: raw[8],
                CmdSet: raw[9],
                CmdId: raw[10],
                Payload: payload);

            result ??= new List<DumlProtocol.Frame>(4);
            result.Add(frame);
            offset += totalLen;
        }

        if (offset > 0)
            _rxBuf.RemoveRange(0, offset);

        if (_rxBuf.Count > 4096)
            _rxBuf.Clear();

        return result;
    }

    private void DispatchFrame(DumlProtocol.Frame frame)
    {
        FrameReceived?.Invoke(frame);

        byte cs = frame.CmdSet;
        byte ci = frame.CmdId;
        byte[] p = frame.Payload;

        // 1. 拍摄/录制键：0x02 / 0x7C
        //    实测字节：0x01 = 单击；0x03 = 长按开始；0x04 = 长按松开
        if (cs == 0x02 && ci == 0x7C && p.Length >= 1)
        {
            if (p[0] == 0x01)
                ShootButtonPressed?.Invoke();
            else if (p[0] == 0x03)
                ShootButtonHeldChanged?.Invoke(true);
            else if (p[0] == 0x04)
                ShootButtonHeldChanged?.Invoke(false);
            else
                UnknownShootFrame?.Invoke(p);
            return;
        }

        // 2. 物理摇杆 X/Y + 切换键：0x04 / 0x57 (len >= 6)
        //    bytes[0..2] = int16_le 摇杆 X (-660..+660, 左负右正)
        //    bytes[2..4] = int16_le 摇杆 Y (-660..+660, 下负上正)
        //    byte[5] & 0x20 = 切换键按住状态
        if (cs == 0x04 && ci == 0x57 && p.Length >= 6)
        {
            short joyX = BinaryPrimitives.ReadInt16LittleEndian(p.AsSpan(0, 2));
            short joyY = BinaryPrimitives.ReadInt16LittleEndian(p.AsSpan(2, 2));
            if (joyX != _lastJoyX || joyY != _lastJoyY)
            {
                _lastJoyX = joyX;
                _lastJoyY = joyY;
                JoystickChanged?.Invoke(joyX, joyY);
            }

            bool pressed = (p[5] & 0x20) != 0;
            if (pressed != _lastSwitchPressed)
            {
                _lastSwitchPressed = pressed;
                SwitchButtonChanged?.Invoke(pressed);
            }
            return;
        }

        // 注：0x04 / 0x27 已实测证实是 1Hz 云台通用提示状态（任意按键都会触发约 1 秒），不能映射为后部扳机

        // 3. 变焦滑杆：0x02 / 0xB8 (len >= 3)
        //    实测字节布局：byte[0] = 0x01(按下) / 0xFF(松开)，byte[2] = 0x01(上推放大) / 0x00(下推缩小)
        if (cs == 0x02 && ci == 0xB8 && p.Length >= 3)
        {
            bool active = p[0] == 0x01;
            int dir = p[2] != 0 ? 1 : -1;
            ZoomSliderChanged?.Invoke(dir, active);
            return;
        }

        // 4. 姿态与工作模式：0x04 / 0x05（高频 50~100Hz）
        //    实测按住后部扳机时 workMode 瞬间变为 0（锁定模式），松手瞬间恢复非 0（延迟 ~15ms）
        if (cs == 0x04 && ci == 0x05)
        {
            var att = DumlProtocol.DecodeAttitude0405(p);
            if (att.HasValue)
            {
                AttitudeReceived?.Invoke(att.Value);

                if (att.Value.WorkMode != 0)
                    _hasSeenActiveWorkMode = true;

                if (_hasSeenActiveWorkMode)
                {
                    bool triggerHeld = att.Value.WorkMode == 0;
                    if (triggerHeld != _lastRearTriggerPressed)
                    {
                        _lastRearTriggerPressed = triggerHeld;
                        RearTriggerChanged?.Invoke(triggerHeld);
                    }
                }
            }
            return;
        }

        // 6. 电池状态：0x05 / 0x06
        if (cs == 0x05 && ci == 0x06)
        {
            var bat = DumlProtocol.DecodeBattery0506(p);
            if (bat.HasValue) BatteryReceived?.Invoke(bat.Value);
        }
    }

    public async Task DisconnectAsync()
    {
        if (_keepaliveCts != null)
        {
            _keepaliveCts.Cancel();
            if (_keepaliveTask != null)
            {
                try { await _keepaliveTask; } catch { }
            }
            _keepaliveCts.Dispose();
            _keepaliveCts = null;
            _keepaliveTask = null;
        }

        if (_notifyChar != null)
        {
            _notifyChar.ValueChanged -= OnNotifyValueChanged;
            _notifyChar = null;
        }

        _writeChar = null;
        _service?.Dispose();
        _service = null;

        _connParamsReq?.Dispose();
        _connParamsReq = null;

        if (_device != null)
        {
            _device.ConnectionStatusChanged -= OnConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _writeLock.Dispose();
    }
}

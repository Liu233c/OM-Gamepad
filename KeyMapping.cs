namespace OmGamepad;

public enum GamepadTarget
{
    None,
    A,
    B,
    X,
    Y,
    LB,
    RB,
    LT,
    RT,
    Up,
    Down,
    Left,
    Right,
    Back,
    Start,
    LS,
    RS
}

public enum StickTarget
{
    LeftStick,
    RightStick,
    None
}

public sealed class KeyMappingConfig
{
    public StickTarget Joystick { get; set; } = StickTarget.LeftStick;
    public GamepadTarget ZoomUp { get; set; } = GamepadTarget.A;
    public GamepadTarget ZoomDown { get; set; } = GamepadTarget.A;
    public GamepadTarget Record { get; set; } = GamepadTarget.LT;
    public GamepadTarget Switch { get; set; } = GamepadTarget.Y;
    public GamepadTarget Trigger { get; set; } = GamepadTarget.RT;

    public static KeyMappingConfig CreateDefault() => new();

    public void ResetToDefault()
    {
        Joystick = StickTarget.LeftStick;
        ZoomUp = GamepadTarget.A;
        ZoomDown = GamepadTarget.A;
        Record = GamepadTarget.LT;
        Switch = GamepadTarget.Y;
        Trigger = GamepadTarget.RT;
    }

    public static KeyMappingConfig Load(string filePath)
    {
        var cfg = CreateDefault();
        try
        {
            if (!File.Exists(filePath)) return cfg;
            foreach (string rawLine in File.ReadAllLines(filePath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string k = line[..eq].Trim();
                string v = line[(eq + 1)..].Trim();

                if (k.Equals("Joystick", StringComparison.OrdinalIgnoreCase) && TryParseStick(v, out var st))
                    cfg.Joystick = st;
                else if (k.Equals("ZoomUp", StringComparison.OrdinalIgnoreCase) && TryParseTarget(v, out var zu))
                    cfg.ZoomUp = zu;
                else if (k.Equals("ZoomDown", StringComparison.OrdinalIgnoreCase) && TryParseTarget(v, out var zd))
                    cfg.ZoomDown = zd;
                else if (k.Equals("Record", StringComparison.OrdinalIgnoreCase) && TryParseTarget(v, out var rec))
                    cfg.Record = rec;
                else if (k.Equals("Switch", StringComparison.OrdinalIgnoreCase) && TryParseTarget(v, out var sw))
                    cfg.Switch = sw;
                else if (k.Equals("Trigger", StringComparison.OrdinalIgnoreCase) && TryParseTarget(v, out var tr))
                    cfg.Trigger = tr;
            }
        }
        catch { }
        return cfg;
    }

    public void Save(string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllLines(filePath, [
                "# OM-Gamepad 自定义按键映射配置文件",
                $"Joystick={Joystick}",
                $"ZoomUp={ZoomUp}",
                $"ZoomDown={ZoomDown}",
                $"Record={Record}",
                $"Switch={Switch}",
                $"Trigger={Trigger}"
            ]);
        }
        catch { }
    }

    public static bool TryParseTarget(string text, out GamepadTarget target)
    {
        string s = text.Trim().ToUpperInvariant();
        target = s switch
        {
            "NONE" or "OFF" or "无" or "禁用" => GamepadTarget.None,
            "A" => GamepadTarget.A,
            "B" => GamepadTarget.B,
            "X" => GamepadTarget.X,
            "Y" => GamepadTarget.Y,
            "LB" or "L1" => GamepadTarget.LB,
            "RB" or "R1" => GamepadTarget.RB,
            "LT" or "L2" => GamepadTarget.LT,
            "RT" or "R2" => GamepadTarget.RT,
            "UP" or "上" => GamepadTarget.Up,
            "DOWN" or "下" => GamepadTarget.Down,
            "LEFT" or "左" => GamepadTarget.Left,
            "RIGHT" or "右" => GamepadTarget.Right,
            "BACK" or "VIEW" or "SELECT" => GamepadTarget.Back,
            "START" or "MENU" => GamepadTarget.Start,
            "LS" or "L3" => GamepadTarget.LS,
            "RS" or "R3" => GamepadTarget.RS,
            _ => (GamepadTarget)(-1)
        };
        return (int)target >= 0;
    }

    public static bool TryParseStick(string text, out StickTarget stick)
    {
        string s = text.Trim().ToUpperInvariant();
        stick = s switch
        {
            "LEFT" or "LEFTSTICK" or "L" or "左" or "左摇杆" => StickTarget.LeftStick,
            "RIGHT" or "RIGHTSTICK" or "R" or "右" or "右摇杆" => StickTarget.RightStick,
            "NONE" or "OFF" or "无" or "禁用" => StickTarget.None,
            _ => (StickTarget)(-1)
        };
        return (int)stick >= 0;
    }

    public static string FormatTarget(GamepadTarget t) => t switch
    {
        GamepadTarget.None => "未映射",
        GamepadTarget.LT => "Xbox LT（左扳机）",
        GamepadTarget.RT => "Xbox RT（右扳机）",
        GamepadTarget.LB => "Xbox LB",
        GamepadTarget.RB => "Xbox RB",
        GamepadTarget.Up => "十字键·上",
        GamepadTarget.Down => "十字键·下",
        GamepadTarget.Left => "十字键·左",
        GamepadTarget.Right => "十字键·右",
        GamepadTarget.LS => "左摇杆按下 (LS)",
        GamepadTarget.RS => "右摇杆按下 (RS)",
        _ => $"Xbox {t}"
    };

    public static string FormatStick(StickTarget s) => s switch
    {
        StickTarget.LeftStick => "Xbox 左摇杆",
        StickTarget.RightStick => "Xbox 右摇杆",
        _ => "未映射"
    };
}

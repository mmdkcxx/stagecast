namespace Stagecast.Core.Input;

/// <summary>
/// Which keys mean which clicker command. Clickers differ by brand, so the operator can change the keys; a command without a
/// list of its own keeps the defaults of <see cref="ClickerKeys"/>. A key belongs to one command only.
/// </summary>
public sealed class ClickerKeyMap
{
    private static readonly ClickerCommand[] Commands = [ClickerCommand.Next, ClickerCommand.Previous, ClickerCommand.Blackout, ClickerCommand.Restart];

    private readonly Dictionary<ClickerCommand, List<int>> _keys = [];

    public ClickerKeyMap(IEnumerable<int>? next = null, IEnumerable<int>? previous = null, IEnumerable<int>? blackout = null, IEnumerable<int>? restart = null)
    {
        var taken = new HashSet<int>();
        IEnumerable<int>?[] lists = [next, previous, blackout, restart];
        // The operator's own lists claim their keys first, so a default never takes a key away from a command that was set.
        for (int i = 0; i < Commands.Length; i++)
        {
            if (lists[i] is { } own) _keys[Commands[i]] = own.Where(k => IsAssignable(k) && taken.Add(k)).ToList();
        }
        for (int i = 0; i < Commands.Length; i++)
        {
            if (lists[i] is null) _keys[Commands[i]] = DefaultKeys(Commands[i]).Where(taken.Add).ToList();
        }
    }

    public static ClickerKeyMap Default { get; } = new();


    public IReadOnlyList<int> KeysFor(ClickerCommand command) => _keys.TryGetValue(command, out var keys) ? keys : [];

    /// <summary>Esc closes windows, and Ctrl, Alt, Shift and the Windows keys are not keys of their own.</summary>
    public static bool IsAssignable(int virtualKey) =>
        virtualKey is > 0 and < 255 and not (0x10 or 0x11 or 0x12 or 0x1B or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5));

    public ClickerCommand Map(int virtualKey, bool ctrl = false, bool alt = false, bool shift = false)
    {
        if (ctrl || alt) return ClickerCommand.None;
        ClickerCommand command = Commands.FirstOrDefault(c => _keys[c].Contains(virtualKey));
        if (shift && !(command == ClickerCommand.Blackout && virtualKey == ClickerKeys.B)) return ClickerCommand.None;
        return command;
    }

    /// <summary>
    /// Keys the global mode takes over: the page and arrow keys, and keys the operator added that nobody types with. Typing keys
    /// (and the default B, full stop, F5) are left to the program that has the focus.
    /// </summary>
    public bool IsGlobalKey(int virtualKey)
    {
        if (Map(virtualKey) == ClickerCommand.None) return false;
        if (ClickerKeys.IsGlobalKey(virtualKey)) return true;
        return !IsTypingKey(virtualKey) && ClickerKeys.Map(virtualKey) == ClickerCommand.None;
    }

    private static bool IsTypingKey(int virtualKey) =>
        virtualKey is 0x08 or 0x09 or 0x0D or 0x20 or 0x2E or (>= 0x30 and <= 0x5A) or (>= 0x60 and <= 0x6F) or (>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF);

    /// <summary>A copy with the key moved to <paramref name="command"/>.</summary>
    public ClickerKeyMap With(ClickerCommand command, int virtualKey)
    {
        if (command == ClickerCommand.None || !IsAssignable(virtualKey)) return this;
        return Copy((c, keys) => c == command ? keys.Where(k => k != virtualKey).Append(virtualKey) : keys.Where(k => k != virtualKey));
    }

    public ClickerKeyMap Without(ClickerCommand command, int virtualKey) =>
        Copy((c, keys) => c == command ? keys.Where(k => k != virtualKey) : keys);

    private ClickerKeyMap Copy(Func<ClickerCommand, List<int>, IEnumerable<int>> change)
    {
        var lists = Commands.Select(c => change(c, _keys[c]).ToList()).ToArray();
        return new ClickerKeyMap(lists[0], lists[1], lists[2], lists[3]);
    }

    private static IEnumerable<int> DefaultKeys(ClickerCommand command) => command switch
    {
        ClickerCommand.Next => [ClickerKeys.PageDown, ClickerKeys.Right, ClickerKeys.Down, ClickerKeys.Space, ClickerKeys.Enter],
        ClickerCommand.Previous => [ClickerKeys.PageUp, ClickerKeys.Left, ClickerKeys.Up, ClickerKeys.Back],
        ClickerCommand.Blackout => [ClickerKeys.B, ClickerKeys.Period],
        ClickerCommand.Restart => [ClickerKeys.F5],
        _ => [],
    };

    public static string KeyName(int virtualKey) => virtualKey switch
    {
        ClickerKeys.PageDown => "Page Down",
        ClickerKeys.PageUp => "Page Up",
        ClickerKeys.Right => "Panah kanan",
        ClickerKeys.Left => "Panah kiri",
        ClickerKeys.Up => "Panah atas",
        ClickerKeys.Down => "Panah bawah",
        ClickerKeys.Space => "Spasi",
        ClickerKeys.Enter => "Enter",
        ClickerKeys.Back => "Backspace",
        ClickerKeys.Period => "Titik (.)",
        0x09 => "Tab",
        0x23 => "End",
        0x24 => "Home",
        0xA6 => "Browser mundur",
        0xA7 => "Browser maju",
        0xAD => "Mute",
        0xAE => "Volume turun",
        0xAF => "Volume naik",
        0xB0 => "Media berikutnya",
        0xB1 => "Media sebelumnya",
        0xB3 => "Play/Pause",
        >= 0x70 and <= 0x87 => $"F{virtualKey - 0x6F}",
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
        _ => $"Tombol 0x{virtualKey:X2}",
    };
}

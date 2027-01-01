using System.Buffers.Binary;
using System.Text;
using Tedd.HwTopology.Platform;

namespace Tedd.HwTopology;

/// <summary>One memory module (DIMM) from the SMBIOS "Memory Device" table.</summary>
/// <param name="DeviceLocator">The slot name from the firmware, for example <c>DIMM_A2</c>.</param>
/// <param name="BankLocator">The bank name from the firmware, for example <c>BANK 1</c> or <c>P0 CHANNEL A</c>.</param>
/// <param name="SizeBytes">The module size in bytes. 0 for an empty slot.</param>
/// <param name="MemoryType">The SMBIOS memory type code (24 = DDR3, 26 = DDR4, 34 = DDR5).</param>
/// <param name="SpeedMHz">The maximum module speed in MT/s, or 0 when unknown.</param>
/// <param name="ConfiguredSpeedMHz">The configured speed in MT/s, or 0 when unknown.</param>
public sealed record MemoryModule(
    string DeviceLocator,
    string BankLocator,
    long SizeBytes,
    int MemoryType,
    int SpeedMHz,
    int ConfiguredSpeedMHz)
{
    /// <summary>True when a module is installed in the slot.</summary>
    public bool IsPopulated => SizeBytes > 0;

    /// <summary>The memory type as text (<c>DDR4</c>, <c>DDR5</c>, ...), or <c>Type n</c> for other codes.</summary>
    public string MemoryTypeName => MemoryType switch
    {
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => $"Type {MemoryType}",
    };
}

/// <summary>
/// Installed memory and memory-channel data. Best-effort: the module data comes from the firmware (SMBIOS).
/// </summary>
/// <remarks>
/// <para>Windows: <c>GetSystemFirmwareTable('RSMB')</c>, available to all users. Linux:
/// <c>/sys/firmware/dmi/tables/DMI</c>, which usually only root can read. When the table is not available,
/// <see cref="IsModuleDataAvailable"/> is false and the module list is empty.</para>
/// <para>SMBIOS has no field for "channel". <see cref="PopulatedChannelCount"/> is an estimate from the slot names that
/// the board vendor wrote. Use it as a hint for memory-bandwidth decisions, and measure when the decision is important.</para>
/// </remarks>
public sealed class MemoryInfo
{
    private static readonly Lazy<MemoryInfo> s_current = new(Read, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly MemoryModule[] _modules;

    /// <summary>The memory data of this machine. The first read does the firmware query.</summary>
    public static MemoryInfo Current => s_current.Value;

    internal MemoryInfo(MemoryModule[] modules, bool available)
    {
        _modules = modules;
        IsModuleDataAvailable = available;
        int populated = 0;
        long installed = 0;
        int speed = 0;
        foreach (MemoryModule module in modules)
        {
            if (!module.IsPopulated) continue;
            populated++;
            installed += module.SizeBytes;
            int moduleSpeed = module.ConfiguredSpeedMHz > 0 ? module.ConfiguredSpeedMHz : module.SpeedMHz;
            if (moduleSpeed > 0) speed = speed == 0 ? moduleSpeed : Math.Min(speed, moduleSpeed);
        }
        PopulatedSlotCount = populated;
        InstalledBytes = installed;
        ConfiguredSpeedMHz = speed;
        PopulatedChannelCount = available ? EstimateChannels(modules) : null;
    }

    /// <summary>True when the SMBIOS memory tables were read.</summary>
    public bool IsModuleDataAvailable { get; }

    /// <summary>All memory slots, with empty slots.</summary>
    public ReadOnlySpan<MemoryModule> Modules => _modules;

    /// <summary>The number of memory slots, or 0 when unknown.</summary>
    public int SlotCount => _modules.Length;

    /// <summary>The number of slots with a module.</summary>
    public int PopulatedSlotCount { get; }

    /// <summary>The sum of the installed module sizes in bytes, or 0 when unknown.</summary>
    public long InstalledBytes { get; }

    /// <summary>The lowest configured module speed in MT/s, or 0 when unknown.</summary>
    public int ConfiguredSpeedMHz { get; }

    /// <summary>
    /// An estimate of the number of memory channels that have one module or more, or null when the slot names give no
    /// channel data. See the remarks of <see cref="MemoryInfo"/>.
    /// </summary>
    public int? PopulatedChannelCount { get; }

    /// <summary>The memory that the process can use in bytes (physical memory, or the container limit). From the .NET GC.</summary>
    public static long TotalAvailableBytes => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    private static MemoryInfo Read()
    {
        try
        {
            byte[]? table = null;
            if (OperatingSystem.IsWindows()) table = ReadWindowsTable();
            else if (OperatingSystem.IsLinux()) table = ReadLinuxTable();
            if (table is not null) return new MemoryInfo(ParseSmbios(table), available: true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
        }
        return new MemoryInfo([], available: false);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static unsafe byte[]? ReadWindowsTable()
    {
        const uint Rsmb = 0x52534D42; // 'RSMB'
        uint size = NativeMethods.GetSystemFirmwareTable(Rsmb, 0, null, 0);
        if (size < 8 || size > 16 * 1024 * 1024) return null;
        byte[] buffer = new byte[size];
        fixed (byte* ptr = buffer)
        {
            uint written = NativeMethods.GetSystemFirmwareTable(Rsmb, 0, ptr, size);
            if (written < 8 || written > size) return null;
        }
        // RawSMBIOSData: 4 bytes of version data, 4 bytes of length, then the table.
        int length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
        return length > 0 && length <= buffer.Length - 8 ? buffer.AsSpan(8, length).ToArray() : null;
    }

    private static byte[]? ReadLinuxTable()
    {
        const string path = "/sys/firmware/dmi/tables/DMI";
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Parses the SMBIOS structure table and returns the Memory Device (type 17) entries.</summary>
    internal static MemoryModule[] ParseSmbios(ReadOnlySpan<byte> table)
    {
        var modules = new List<MemoryModule>();
        int offset = 0;
        while (offset + 4 <= table.Length)
        {
            byte type = table[offset];
            int length = table[offset + 1];
            if (length < 4 || offset + length > table.Length) break;
            ReadOnlySpan<byte> formatted = table.Slice(offset, length);

            // The strings follow the formatted area. Two zero bytes end the structure.
            int stringsStart = offset + length;
            int end = stringsStart;
            while (end + 1 < table.Length && (table[end] != 0 || table[end + 1] != 0)) end++;
            ReadOnlySpan<byte> strings = table[stringsStart..Math.Min(end + 1, table.Length)];

            if (type == 17 && length >= 0x15)
            {
                int rawSize = BinaryPrimitives.ReadUInt16LittleEndian(formatted[0x0C..]);
                long sizeBytes = rawSize switch
                {
                    0 or 0xFFFF => 0,
                    0x7FFF when length >= 0x20 => (long)(BinaryPrimitives.ReadUInt32LittleEndian(formatted[0x1C..]) & 0x7FFFFFFF) * 1024 * 1024,
                    _ => (rawSize & 0x8000) != 0 ? (rawSize & 0x7FFF) * 1024L : rawSize * 1024L * 1024L,
                };
                int speed = length >= 0x17 ? BinaryPrimitives.ReadUInt16LittleEndian(formatted[0x15..]) : 0;
                int configured = length >= 0x22 ? BinaryPrimitives.ReadUInt16LittleEndian(formatted[0x20..]) : 0;
                modules.Add(new MemoryModule(
                    GetString(strings, formatted[0x10]),
                    GetString(strings, formatted[0x11]),
                    sizeBytes,
                    formatted[0x12],
                    speed == 0xFFFF ? 0 : speed,
                    configured == 0xFFFF ? 0 : configured));
            }
            else if (type == 127)
            {
                break;
            }

            offset = end + 2;
        }
        return [.. modules];
    }

    private static string GetString(ReadOnlySpan<byte> strings, int number)
    {
        if (number == 0) return string.Empty;
        int current = 1;
        while (!strings.IsEmpty)
        {
            int zero = strings.IndexOf((byte)0);
            ReadOnlySpan<byte> text = zero < 0 ? strings : strings[..zero];
            if (current == number) return Encoding.ASCII.GetString(text).Trim();
            if (zero < 0) break;
            strings = strings[(zero + 1)..];
            current++;
        }
        return string.Empty;
    }

    /// <summary>
    /// Estimates the number of populated channels from the slot names. Recognized forms: <c>CHANNEL A</c>,
    /// <c>ChannelB-DIMM0</c>, <c>P0 CHANNEL C</c>, <c>DIMM_A1</c>, <c>DIMM B2</c>, <c>CPU1_DIMM_A1</c>.
    /// </summary>
    internal static int? EstimateChannels(ReadOnlySpan<MemoryModule> modules)
    {
        var channels = new HashSet<string>(StringComparer.Ordinal);
        bool anyPopulated = false;
        foreach (MemoryModule module in modules)
        {
            if (!module.IsPopulated) continue;
            anyPopulated = true;
            string text = (module.BankLocator + " " + module.DeviceLocator).ToUpperInvariant();
            string? channel = ChannelAfter(text, "CHANNEL") ?? DimmLetter(text);
            if (channel is null) return null;
            channels.Add(SocketPrefix(text) + channel);
        }
        return anyPopulated ? channels.Count : null;

        static string? ChannelAfter(string text, string keyword)
        {
            int at = text.IndexOf(keyword, StringComparison.Ordinal);
            if (at < 0) return null;
            int i = at + keyword.Length;
            while (i < text.Length && text[i] is ' ' or '_' or '-') i++;
            return i < text.Length && char.IsAsciiLetterOrDigit(text[i]) ? text[i].ToString() : null;
        }

        // "DIMM_A1": the letter is the channel and the digit is the slot in the channel.
        static string? DimmLetter(string text)
        {
            int at = text.IndexOf("DIMM", StringComparison.Ordinal);
            if (at < 0) return null;
            int i = at + 4;
            while (i < text.Length && text[i] is ' ' or '_' or '-') i++;
            return i + 1 < text.Length && char.IsAsciiLetter(text[i]) && char.IsAsciiDigit(text[i + 1]) ? text[i].ToString() : null;
        }

        // "P0", "CPU1" or "NODE 1" before the channel name keeps channels of different sockets apart.
        static string SocketPrefix(string text)
        {
            foreach (string keyword in (ReadOnlySpan<string>)["CPU", "NODE", "P"])
            {
                int at = text.IndexOf(keyword, StringComparison.Ordinal);
                while (at >= 0)
                {
                    bool wordStart = at == 0 || !char.IsAsciiLetterOrDigit(text[at - 1]);
                    int i = at + keyword.Length;
                    while (i < text.Length && text[i] == ' ') i++;
                    if (wordStart && i < text.Length && char.IsAsciiDigit(text[i])) return keyword + text[i] + ":";
                    at = text.IndexOf(keyword, at + 1, StringComparison.Ordinal);
                }
            }
            return string.Empty;
        }
    }
}

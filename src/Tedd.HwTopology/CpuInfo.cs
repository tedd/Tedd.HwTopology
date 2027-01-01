using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Arm = System.Runtime.Intrinsics.Arm;
using X86 = System.Runtime.Intrinsics.X86;

namespace Tedd.HwTopology;

/// <summary>The CPU manufacturer.</summary>
public enum CpuVendor
{
    /// <summary>Not known.</summary>
    Unknown = 0,
    /// <summary>Intel.</summary>
    Intel,
    /// <summary>AMD (and Hygon).</summary>
    Amd,
    /// <summary>An Arm architecture CPU. The implementer is not identified.</summary>
    Arm,
    /// <summary>A different vendor.</summary>
    Other,
}

/// <summary>
/// Instruction-set support of the process, as the .NET runtime reports it. A flag is set only when the runtime can use
/// the instruction set (hardware support and runtime configuration).
/// </summary>
[Flags]
public enum CpuFeatures : ulong
{
    /// <summary>No feature.</summary>
    None = 0,
#pragma warning disable CS1591 // The names are the instruction-set names.
    Sse2 = 1UL << 0,
    Sse3 = 1UL << 1,
    Ssse3 = 1UL << 2,
    Sse41 = 1UL << 3,
    Sse42 = 1UL << 4,
    Avx = 1UL << 5,
    Avx2 = 1UL << 6,
    Fma = 1UL << 7,
    Bmi1 = 1UL << 8,
    Bmi2 = 1UL << 9,
    Popcnt = 1UL << 10,
    Lzcnt = 1UL << 11,
    Aes = 1UL << 12,
    Pclmulqdq = 1UL << 13,
    Avx512F = 1UL << 14,
    Avx512BW = 1UL << 15,
    Avx512DQ = 1UL << 16,
    Avx512CD = 1UL << 17,
    Avx512Vbmi = 1UL << 18,
    AvxVnni = 1UL << 19,
    X86Serialize = 1UL << 20,
    AdvSimd = 1UL << 32,
    ArmAes = 1UL << 33,
    ArmCrc32 = 1UL << 34,
    ArmSha256 = 1UL << 35,
    ArmDp = 1UL << 36,
    ArmRdm = 1UL << 37,
#pragma warning restore CS1591
}

/// <summary>
/// CPU identification. The values come from .NET (<see cref="RuntimeInformation"/>, the <c>IsSupported</c> properties
/// of the hardware intrinsics) and from CPUID on x86. The instance is made one time and cached.
/// </summary>
public sealed class CpuInfo
{
    private static readonly Lazy<CpuInfo> s_current = new(static () => new CpuInfo(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The CPU of this process.</summary>
    public static CpuInfo Current => s_current.Value;

    private CpuInfo()
    {
        Architecture = RuntimeInformation.ProcessArchitecture;
        Features = DetectFeatures();
        VendorString = string.Empty;
        Brand = string.Empty;

        if (X86.X86Base.IsSupported)
        {
            (int maxLeaf, int ebx, int ecx, int edx) = X86.X86Base.CpuId(0, 0);
            VendorString = RegistersToString([ebx, edx, ecx]);
            Vendor = VendorString switch
            {
                "GenuineIntel" => CpuVendor.Intel,
                "AuthenticAMD" or "HygonGenuine" => CpuVendor.Amd,
                _ => CpuVendor.Other,
            };

            if (maxLeaf >= 1)
            {
                (int eax1, _, int ecx1, _) = X86.X86Base.CpuId(1, 0);
                int baseFamily = (eax1 >> 8) & 0xF;
                int baseModel = (eax1 >> 4) & 0xF;
                Stepping = eax1 & 0xF;
                Family = baseFamily == 0xF ? baseFamily + ((eax1 >> 20) & 0xFF) : baseFamily;
                Model = baseFamily is 0x6 or 0xF ? baseModel | (((eax1 >> 16) & 0xF) << 4) : baseModel;
                IsHypervisorPresent = (ecx1 & (1 << 31)) != 0;
            }
            if (maxLeaf >= 7)
            {
                (_, _, _, int edx7) = X86.X86Base.CpuId(7, 0);
                ReportsHybrid = (edx7 & (1 << 15)) != 0;
            }

            (int maxExtended, _, _, _) = X86.X86Base.CpuId(unchecked((int)0x80000000), 0);
            if ((uint)maxExtended >= 0x80000004)
            {
                Span<int> registers = stackalloc int[12];
                for (int leaf = 0; leaf < 3; leaf++)
                {
                    (int a, int b, int c, int d) = X86.X86Base.CpuId(unchecked((int)0x80000002) + leaf, 0);
                    registers[leaf * 4] = a;
                    registers[leaf * 4 + 1] = b;
                    registers[leaf * 4 + 2] = c;
                    registers[leaf * 4 + 3] = d;
                }
                Brand = RegistersToString(registers);
            }
        }
        else if (Architecture is Architecture.Arm64 or Architecture.Arm)
        {
            Vendor = CpuVendor.Arm;
        }
    }

    /// <summary>The process architecture (x64, Arm64, and so on).</summary>
    public Architecture Architecture { get; }

    /// <summary>The CPU vendor.</summary>
    public CpuVendor Vendor { get; }

    /// <summary>The CPUID vendor string on x86 (for example <c>AuthenticAMD</c>). Empty on other architectures.</summary>
    public string VendorString { get; }

    /// <summary>The CPUID brand string on x86 (for example <c>AMD Ryzen 9 5950X 16-Core Processor</c>). Empty when not available.</summary>
    public string Brand { get; }

    /// <summary>The x86 display family, or 0.</summary>
    public int Family { get; }

    /// <summary>The x86 display model, or 0.</summary>
    public int Model { get; }

    /// <summary>The x86 stepping, or 0.</summary>
    public int Stepping { get; }

    /// <summary>True when CPUID reports a hypervisor. Topology data in a virtual machine can be synthetic.</summary>
    public bool IsHypervisorPresent { get; }

    /// <summary>True when CPUID leaf 7 reports a hybrid processor (Intel P/E-cores).</summary>
    public bool ReportsHybrid { get; }

    /// <summary>The instruction sets that the runtime can use.</summary>
    public CpuFeatures Features { get; }

    /// <summary>The widest hardware-accelerated vector size in bits (512, 256, 128 or 0).</summary>
    public int MaxVectorBits =>
        Vector512.IsHardwareAccelerated ? 512 : Vector256.IsHardwareAccelerated ? 256 : Vector128.IsHardwareAccelerated ? 128 : 0;

    /// <summary>The size of <see cref="Vector{T}"/> in bits. The JIT selects this size for portable SIMD code.</summary>
    public int PreferredVectorBits => Vector.IsHardwareAccelerated ? Vector<byte>.Count * 8 : 0;

    /// <summary>Returns true when all given features are available.</summary>
    public bool Has(CpuFeatures features) => (Features & features) == features;

    /// <inheritdoc />
    public override string ToString() =>
        $"{(Brand.Length > 0 ? Brand : Vendor.ToString())} ({Architecture}, family {Family:X}h model {Model:X}h stepping {Stepping}, vector {MaxVectorBits} bit)";

    private static CpuFeatures DetectFeatures()
    {
        CpuFeatures f = CpuFeatures.None;
        if (X86.Sse2.IsSupported) f |= CpuFeatures.Sse2;
        if (X86.Sse3.IsSupported) f |= CpuFeatures.Sse3;
        if (X86.Ssse3.IsSupported) f |= CpuFeatures.Ssse3;
        if (X86.Sse41.IsSupported) f |= CpuFeatures.Sse41;
        if (X86.Sse42.IsSupported) f |= CpuFeatures.Sse42;
        if (X86.Avx.IsSupported) f |= CpuFeatures.Avx;
        if (X86.Avx2.IsSupported) f |= CpuFeatures.Avx2;
        if (X86.Fma.IsSupported) f |= CpuFeatures.Fma;
        if (X86.Bmi1.IsSupported) f |= CpuFeatures.Bmi1;
        if (X86.Bmi2.IsSupported) f |= CpuFeatures.Bmi2;
        if (X86.Popcnt.IsSupported) f |= CpuFeatures.Popcnt;
        if (X86.Lzcnt.IsSupported) f |= CpuFeatures.Lzcnt;
        if (X86.Aes.IsSupported) f |= CpuFeatures.Aes;
        if (X86.Pclmulqdq.IsSupported) f |= CpuFeatures.Pclmulqdq;
        if (X86.Avx512F.IsSupported) f |= CpuFeatures.Avx512F;
        if (X86.Avx512BW.IsSupported) f |= CpuFeatures.Avx512BW;
        if (X86.Avx512DQ.IsSupported) f |= CpuFeatures.Avx512DQ;
        if (X86.Avx512CD.IsSupported) f |= CpuFeatures.Avx512CD;
        if (X86.Avx512Vbmi.IsSupported) f |= CpuFeatures.Avx512Vbmi;
        if (X86.AvxVnni.IsSupported) f |= CpuFeatures.AvxVnni;
        if (X86.X86Serialize.IsSupported) f |= CpuFeatures.X86Serialize;
        if (Arm.AdvSimd.IsSupported) f |= CpuFeatures.AdvSimd;
        if (Arm.Aes.IsSupported) f |= CpuFeatures.ArmAes;
        if (Arm.Crc32.IsSupported) f |= CpuFeatures.ArmCrc32;
        if (Arm.Sha256.IsSupported) f |= CpuFeatures.ArmSha256;
        if (Arm.Dp.IsSupported) f |= CpuFeatures.ArmDp;
        if (Arm.Rdm.IsSupported) f |= CpuFeatures.ArmRdm;
        return f;
    }

    private static string RegistersToString(ReadOnlySpan<int> registers)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(registers);
        int end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        return Encoding.ASCII.GetString(bytes).Trim();
    }
}

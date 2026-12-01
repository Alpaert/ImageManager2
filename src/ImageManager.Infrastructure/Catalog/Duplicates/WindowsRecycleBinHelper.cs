using System.Runtime.InteropServices;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 回收站删除抽象接口，允许集成测试注入替身而不污染宿主机回收站。
/// </summary>
internal interface IRecycleBinOperator
{
    bool TrySendToRecycleBin(string filePath, out string? error);
}

/// <summary>
/// Windows 原生 SHFileOperationW（FO_DELETE + FOF_ALLOWUNDO）实现，
/// 同时兼容 x64 默认对齐与 x86 Pack=1 结构体布局，支持 Unicode 路径与短暂文件锁重试。
/// </summary>
internal sealed class WindowsRecycleBinOperator : IRecycleBinOperator
{
    public static WindowsRecycleBinOperator Instance { get; } = new();

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;
    private const ushort RecycleFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi;

    public bool TrySendToRecycleBin(string filePath, out string? error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = "当前操作系统不支持 Windows 回收站接口。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "目标文件不存在。";
            return false;
        }

        var fullPath = Path.GetFullPath(filePath);
        var doubleNullPath = fullPath + "\0\0";

        int lastCode = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            lastCode = InvokeDeleteToRecycleBin(doubleNullPath, out var aborted);
            if (lastCode == 0 && !aborted && !File.Exists(fullPath))
            {
                error = null;
                return true;
            }

            if (attempt < 3)
                Thread.Sleep(35);
        }

        error = $"移入系统回收站失败 (SHFileOperation=0x{lastCode:X})";
        return false;
    }

    private static int InvokeDeleteToRecycleBin(string doubleNullPath, out bool aborted)
    {
        if (IntPtr.Size == 8)
        {
            var op64 = new ShFileOpStruct64
            {
                wFunc = FoDelete,
                pFrom = doubleNullPath,
                fFlags = RecycleFlags
            };
            var code = SHFileOperation64(ref op64);
            aborted = op64.fAnyOperationsAborted;
            return code;
        }

        var op32 = new ShFileOpStruct32
        {
            wFunc = FoDelete,
            pFrom = doubleNullPath,
            fFlags = RecycleFlags
        };
        var res32 = SHFileOperation32(ref op32);
        aborted = op32.fAnyOperationsAborted;
        return res32;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct64
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct ShFileOpStruct32
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation64(ref ShFileOpStruct64 fileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation32(ref ShFileOpStruct32 fileOp);
}

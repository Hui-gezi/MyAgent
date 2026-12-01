using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MyAgent.Desktop;

/// <summary>
/// 任务栏/Alt+Tab/标题栏图标接管：运行时窗口图标来自 Window.Icon（WPF 会把
/// logo.png 从 256px 现场降采样成 24/48px HICON，小图标发虚），exe 内嵌的
/// app.ico 多尺寸帧完全没被用上。这里绕过 WPF 图标管线，用 LoadImage 直接从
/// exe 图标资源（Roslyn ApplicationIcon 固定资源 ID 32512）按系统请求尺寸取帧
/// ——Windows 自动挑选 ico 中最合适的帧缩放——再经 WM_SETICON 发给窗口。
/// 按窗口 DPI 换算尺寸（PerMonitorV2），WM_DPICHANGED 后重设，窗口销毁时释放。
/// </summary>
internal sealed class WindowIconInterop
{
    private const int WM_SETICON = 0x0080;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_DESTROY = 0x0002;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const int SM_CXICON = 11;
    private const int SM_CXSMICON = 49;
    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;
    private const uint IMAGE_ICON = 1;
    private const int EXE_ICON_RESOURCE_ID = 32512; // Roslyn 嵌入 ApplicationIcon 的固定资源 ID

    private readonly HwndSource _source;
    private readonly Dispatcher _dispatcher;
    private IntPtr _small;
    private IntPtr _big;

    public static void Attach(Window window) => _ = new WindowIconInterop(window);

    private WindowIconInterop(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _source = HwndSource.FromHwnd(helper.EnsureHandle())
                  ?? throw new InvalidOperationException("无法创建窗口句柄");
        _dispatcher = window.Dispatcher;
        _source.AddHook(WndProc);
        // 注意：EnsureHandle() 创建句柄时会同步走完 OnSourceInitialized（WPF 在其中
        // 应用 Window.Icon 并 raise 事件），返回后再订阅 SourceInitialized 会错过事件。
        // 此时 WPF 的 logo.png 图标已设置完毕，直接覆写即可；Loaded 再补一次，
        // 兜住 WPF 后续可能的 UpdateIcon（主题/样式变化等路径）。
        Apply(_source.Handle);
        window.Loaded += (_, _) => Apply(_source.Handle);
        // Explorer 在任务栏按钮创建时取一次图标就不再更新：若那一刻窗口图标尚未
        // 生效（启动时序竞争），按钮会一直空白。窗口真正渲染完成后做一次
        // 「置空 → 重设」翻转，强制 Explorer 刷新按钮图标（现场实验验证有效）。
        window.ContentRendered += (_, _) =>
            _dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Refresh(_source.Handle));
    }

    /// <summary>置空再重设大/小图标：NULL→icon 的状态翻转让 Explorer 重取任务栏图标。</summary>
    private void Refresh(IntPtr hwnd)
    {
        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, IntPtr.Zero);
        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, IntPtr.Zero);
        Apply(hwnd);
    }

    private void Apply(IntPtr hwnd)
    {
        var dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        var small = GetSystemMetrics(SM_CXSMICON) * (int)dpi / 96;
        var big = GetSystemMetrics(SM_CXICON) * (int)dpi / 96;
        SetIcon(hwnd, ICON_SMALL, small, ref _small);
        SetIcon(hwnd, ICON_BIG, big, ref _big);
        // WindowStyle=None 的 WPF 窗口不设窗口类图标（GCLP_HICON* 为 0），
        // Explorer 的兜底取图路径会拿到空白。补上类图标，双保险。
        if (_small != IntPtr.Zero) SetClassLongPtr(hwnd, GCLP_HICONSM, _small);
        if (_big != IntPtr.Zero) SetClassLongPtr(hwnd, GCLP_HICON, _big);
    }

    private static void SetIcon(IntPtr hwnd, int kind, int size, ref IntPtr previous)
    {
        if (size <= 0) return;
        var icon = LoadImage(GetModuleHandle(null), (IntPtr)EXE_ICON_RESOURCE_ID,
                             IMAGE_ICON, size, size, 0 /* LR_DEFAULTCOLOR */);
        if (icon == IntPtr.Zero) return; // 资源缺失（如单文件发布形态变化）时保留 WPF 兜底图标
        SendMessage(hwnd, WM_SETICON, (IntPtr)kind, icon);
        if (previous != IntPtr.Zero) DestroyIcon(previous);
        previous = icon;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_DPICHANGED:
                // WPF 自己的 DPI 处理可能随后重设 Window.Icon，排到队列尾部再覆写。
                _dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Apply(hwnd));
                break;
            case WM_DESTROY:
                _source.RemoveHook(WndProc);
                if (_small != IntPtr.Zero) { DestroyIcon(_small); _small = IntPtr.Zero; }
                if (_big != IntPtr.Zero) { DestroyIcon(_big); _big = IntPtr.Zero; }
                break;
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClassLongPtr(IntPtr hwnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}

using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Transcribe.Core;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Transcribe.App;

/// <summary>
/// Renders the summary card (<c>summary.json</c>) offline with WebView2 to a
/// PNG image and a PDF of the same page: an off-screen controller on a hidden
/// window, on a dedicated STA thread with its own message pump, so it can be
/// awaited from any thread. The card page is self-contained (no network).
/// Throws when the outputs could not be rendered; the caller reports that as
/// a milestone.
/// </summary>
internal static class CardImageRenderer
{
    private const string MessageFilter = "document.documentElement.scrollHeight";

    /// <summary>CSS pixels per inch: the print page size is given in inches.</summary>
    private const double CssPixelsPerInch = 96d;

    /// <summary>
    /// Renders the card file <paramref name="cardPath"/> to the image
    /// <paramref name="imagePath"/> (PNG) and the PDF <paramref name="pdfPath"/>.
    /// </summary>
    public static Task RenderAsync(string cardPath, string imagePath, string pdfPath)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Render(cardPath, imagePath, pdfPath);
                completion.TrySetResult();
            }
            catch (Exception exc)
            {
                completion.TrySetException(exc);
            }
        })
        {
            IsBackground = true,
            Name = "summary card image",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void Render(string cardPath, string imagePath, string pdfPath)
    {
        var card = SummaryCardParser.Parse(File.ReadAllText(cardPath))
            ?? throw new InvalidOperationException("the summary card is not readable");
        var html = SummaryCardHtml.Render(card);

        // The user data folder goes through WebView2's documented override
        // variable: the projected CreateAsync overload that takes the folder
        // is not available to this target framework.
        var userDataFolder = Path.Combine(AppPaths.BaseDir, "webview2");
        Directory.CreateDirectory(userDataFolder);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userDataFolder);
        var environment = Pump(CoreWebView2Environment.CreateAsync());
        using var window = HiddenWindow.Create();
        var controller = Pump(environment.CreateCoreWebView2ControllerAsync(
            CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window.Handle)));
        try
        {
            // One device pixel per CSS pixel whatever the monitor's DPI, so the
            // image is always SummaryCardHtml.Width pixels wide.
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1.0;
            controller.Bounds = new Rect(0, 0, SummaryCardHtml.Width, 1);

            var navigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CoreWebView2.NavigationCompleted += (_, args) => navigated.TrySetResult(args.IsSuccess);
            controller.CoreWebView2.NavigateToString(html);
            if (!Pump(navigated.Task))
            {
                throw new InvalidOperationException("the card page did not load in WebView2");
            }

            // Size the viewport to the document so the capture shows the whole card.
            var height = JsonElement.Parse(Pump(controller.CoreWebView2.ExecuteScriptAsync(MessageFilter))).GetInt32();
            controller.Bounds = new Rect(0, 0, SummaryCardHtml.Width, Math.Max(height, 1));
            Pump(Task.Delay(150)); // let the resized viewport re-layout before the capture

            using var stream = File.Create(imagePath);
            Pump(controller.CoreWebView2.CapturePreviewAsync(
                CoreWebView2CapturePreviewImageFormat.Png, stream.AsRandomAccessStream()));

            // The PDF prints the same loaded page: one page exactly the card's
            // size (no margins, no header/footer) with the tinted panels, so the
            // text stays selectable and the card is not split across pages.
            var print = environment.CreatePrintSettings();
            print.ShouldPrintBackgrounds = true;
            print.ShouldPrintHeaderAndFooter = false;
            print.PageWidth = SummaryCardHtml.Width / CssPixelsPerInch;
            print.PageHeight = Math.Max(height, 1) / CssPixelsPerInch + 0.05; // a little air: no sliver on a second page
            print.MarginTop = 0;
            print.MarginBottom = 0;
            print.MarginLeft = 0;
            print.MarginRight = 0;
            if (!Pump(controller.CoreWebView2.PrintToPdfAsync(pdfPath, print)))
            {
                throw new InvalidOperationException("the card page could not be printed to PDF");
            }
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>
    /// Waits for <paramref name="task"/> while dispatching the thread's window
    /// messages: WebView2 delivers its completions through them, so a plain
    /// blocking wait would deadlock.
    /// </summary>
    private static T Pump<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            if (PeekMessageW(out var message, IntPtr.Zero, 0, 0, PmRemove))
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
            else
            {
                // waits for input or 50 ms (the result is irrelevant: the loop
                // only needs the thread to yield while it keeps pumping)
                _ = MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 50, QsAllInput, MwmoInputAvailable);
            }
        }

        return task.GetAwaiter().GetResult();
    }

    private static void Pump(Task task) =>
        Pump(task.ContinueWith(
            t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default));

    private static T Pump<T>(IAsyncOperation<T> operation) => Pump(AsTask(operation));

    private static void Pump(IAsyncAction action) => Pump(AsTask(action));

    private static async Task<T> AsTask<T>(IAsyncOperation<T> operation) => await operation;

    private static async Task AsTask(IAsyncAction action) => await action;

    private const uint PmRemove = 0x0001;
    private const uint QsAllInput = 0x04FF;
    private const uint MwmoInputAvailable = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out NativeMessage message, IntPtr window, uint min, uint max, uint remove);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr DispatchMessageW(ref NativeMessage message);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint milliseconds, uint wakeMask, uint flags);

    /// <summary>
    /// A hidden, off-screen top-level window: the parent HWND the WebView2
    /// controller needs. Never shown; destroyed on dispose.
    /// </summary>
    private sealed class HiddenWindow : IDisposable
    {
        private const string ClassName = "TranscribeSummaryCardWindow";
        private const uint WsPopup = 0x80000000;
        private const int ErrorClassAlreadyExists = 1410;

        // static: keeps the marshaled procedure alive while windows use it
        private static readonly WindowProcedure Procedure = DefaultProcedure;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint Style;
            public WindowProcedure Procedure;
            public int ClassExtra;
            public int WindowExtra;
            public IntPtr Instance;
            public IntPtr Icon;
            public IntPtr Cursor;
            public IntPtr Background;
            public string? MenuName;
            public string ClassName;
        }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassW(ref WindowClass windowClass);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(
            uint extendedStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? moduleName);

        private static IntPtr DefaultProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam) =>
            DefWindowProcW(window, message, wParam, lParam);

        public IntPtr Handle { get; }

        private HiddenWindow(IntPtr handle) => Handle = handle;

        public static HiddenWindow Create()
        {
            var instance = GetModuleHandleW(null);
            var windowClass = new WindowClass
            {
                Procedure = Procedure,
                Instance = instance,
                ClassName = ClassName,
            };
            if (RegisterClassW(ref windowClass) == 0 && Marshal.GetLastWin32Error() != ErrorClassAlreadyExists)
            {
                throw new InvalidOperationException(
                    $"could not register the card renderer window class (error {Marshal.GetLastWin32Error()})");
            }

            // WS_POPUP without WS_VISIBLE: the window exists but is never shown.
            var handle = CreateWindowExW(
                0, ClassName, ClassName, WsPopup,
                -32000, -32000, SummaryCardHtml.Width, 600,
                IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"could not create the card renderer window (error {Marshal.GetLastWin32Error()})");
            }

            return new HiddenWindow(handle);
        }

        public void Dispose() => DestroyWindow(Handle);
    }
}

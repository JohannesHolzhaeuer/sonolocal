using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Transcribe.Core;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Transcribe.App;

/// <summary>
/// Renders the summary card (<c>summary.json</c>) offline with WebView2 to a
/// PNG image and a PDF of the same page: a controller on an off-screen window
/// (shown, so WebView2 renders its frames - a window that is never shown gets
/// no frames and the capture would wait minutes for one - but placed far
/// outside every monitor, never activated and without a taskbar button), on a
/// dedicated STA thread with its own message pump, so it can be awaited from
/// any thread. The stages of the rendering are reported through the <c>stage</c>
/// callback; a cancelled token or the <see cref="Timeout"/> ends it with an
/// exception. The card page is self-contained (no network). Throws when the
/// outputs could not be rendered; the caller reports that as a milestone.
/// </summary>
internal static class CardImageRenderer
{
    private const string MessageFilter = "document.documentElement.scrollHeight";

    /// <summary>CSS pixels per inch: the print page size is given in inches.</summary>
    public const double CssPixelsPerInch = 96d;

    /// <summary>
    /// How long the whole rendering may take: a render on this machine takes
    /// about a second (WebView2 starting, the page loading, the capture, the
    /// PDF); a hung WebView2 ends the run after this time instead of blocking
    /// it forever.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Renders the card file <paramref name="cardPath"/> to the image
    /// <paramref name="imagePath"/> (PNG) and the PDF <paramref name="pdfPath"/>,
    /// reporting its stages to <paramref name="stage"/> as it goes.
    /// </summary>
    public static Task RenderAsync(
        string cardPath, string imagePath, string pdfPath, Action<CardRenderStage> stage, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Render(cardPath, imagePath, pdfPath, stage, cancellationToken);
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

    private static void Render(
        string cardPath, string imagePath, string pdfPath, Action<CardRenderStage> stage, CancellationToken cancellationToken)
    {
        stage(new CardRenderStage(5, "starting the card renderer (WebView2) ..."));
        var card = SummaryCardParser.Parse(File.ReadAllText(cardPath))
            ?? throw new InvalidOperationException("the summary card is not readable");
        var html = SummaryCardHtml.Render(card);

        // The user data folder goes through WebView2's documented override
        // variable: the projected CreateAsync overload that takes the folder
        // is not available to this target framework.
        var userDataFolder = Path.Combine(AppPaths.BaseDir, "webview2");
        Directory.CreateDirectory(userDataFolder);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userDataFolder);
        var pump = new MessagePump(Timeout, cancellationToken);
        var environment = pump.Wait(CoreWebView2Environment.CreateAsync());
        using var window = OffscreenWindow.Create();
        var controller = pump.Wait(environment.CreateCoreWebView2ControllerAsync(
            CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window.Handle)));
        try
        {
            // One device pixel per CSS pixel whatever the monitor's DPI, so the
            // image is always SummaryCardHtml.Width pixels wide.
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1.0;
            controller.Bounds = new Rect(0, 0, SummaryCardHtml.Width, 1);

            stage(new CardRenderStage(25, "loading the card page ..."));
            var navigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CoreWebView2.NavigationCompleted += (_, args) => navigated.TrySetResult(args.IsSuccess);
            controller.CoreWebView2.NavigateToString(html);
            if (!pump.Wait(navigated.Task))
            {
                throw new InvalidOperationException("the card page did not load in WebView2");
            }

            // Size the viewport to the document so the capture shows the whole card.
            var height = JsonElement.Parse(pump.Wait(controller.CoreWebView2.ExecuteScriptAsync(MessageFilter))).GetInt32();
            controller.Bounds = new Rect(0, 0, SummaryCardHtml.Width, Math.Max(height, 1));
            pump.Wait(Task.Delay(150, cancellationToken)); // let the resized viewport re-layout before the capture

            stage(new CardRenderStage(50, "capturing the picture (summary.png) ..."));
            using (var stream = File.Create(imagePath))
            {
                pump.Wait(controller.CoreWebView2.CapturePreviewAsync(
                    CoreWebView2CapturePreviewImageFormat.Png, stream.AsRandomAccessStream()));
            }

            // The PDF prints the same loaded page: one page exactly the card's
            // size (no margins, no header/footer) with the tinted panels, so the
            // text stays selectable and the card is not split across pages.
            stage(new CardRenderStage(85, "printing the PDF (summary.pdf) ..."));
            var print = environment.CreatePrintSettings();
            print.ShouldPrintBackgrounds = true;
            print.ShouldPrintHeaderAndFooter = false;
            print.PageWidth = SummaryCardHtml.Width / CssPixelsPerInch;
            print.PageHeight = Math.Max(height, 1) / CssPixelsPerInch + 0.05; // a little air: no sliver on a second page
            print.MarginTop = 0;
            print.MarginBottom = 0;
            print.MarginLeft = 0;
            print.MarginRight = 0;
            if (!pump.Wait(controller.CoreWebView2.PrintToPdfAsync(pdfPath, print)))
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
    /// Waits for WebView2's operations while dispatching the thread's window
    /// messages: WebView2 delivers its completions through them, so a plain
    /// blocking wait would deadlock. Every wait ends with an <see
    /// cref="OperationCanceledException"/> once the token is cancelled, and
    /// with a <see cref="TimeoutException"/> once <see cref="Timeout"/> passed
    /// since the pump was created (the whole rendering shares the one deadline).
    /// </summary>
    private sealed class MessagePump(TimeSpan timeout, CancellationToken cancellationToken)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public T Wait<T>(Task<T> task)
        {
            while (!task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_clock.Elapsed > timeout)
                {
                    throw new TimeoutException($"the summary card was not rendered within {timeout.TotalSeconds:0} s");
                }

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

        public void Wait(Task task) => Wait(task.ContinueWith(
            t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default));

        public T Wait<T>(IAsyncOperation<T> operation) => Wait(AsTask(operation));

        public void Wait(IAsyncAction action) => Wait(AsTask(action));

        private static async Task<T> AsTask<T>(IAsyncOperation<T> operation) => await operation;

        private static async Task AsTask(IAsyncAction action) => await action;
    }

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
    /// An off-screen top-level window: the parent HWND the WebView2 controller
    /// needs. It is shown (WebView2 renders frames for a shown window only) at
    /// Windows' minimized-window position, far outside every monitor, as a tool
    /// window that never takes the focus and has no taskbar button; destroyed
    /// on dispose.
    /// </summary>
    private sealed class OffscreenWindow : IDisposable
    {
        private const string ClassName = "TranscribeSummaryCardWindow";
        private const uint WsPopup = 0x80000000;
        private const uint WsExToolWindow = 0x00000080;
        private const uint WsExNoActivate = 0x08000000;
        private const int SwShownoActivate = 4;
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

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? moduleName);

        private static IntPtr DefaultProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam) =>
            DefWindowProcW(window, message, wParam, lParam);

        public IntPtr Handle { get; }

        private OffscreenWindow(IntPtr handle) => Handle = handle;

        public static OffscreenWindow Create()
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

            // A tool window that never activates, at the position Windows puts
            // minimized windows at (-32000): shown, but nowhere in sight.
            var handle = CreateWindowExW(
                WsExToolWindow | WsExNoActivate, ClassName, ClassName, WsPopup,
                -32000, -32000, SummaryCardHtml.Width, 600,
                IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"could not create the card renderer window (error {Marshal.GetLastWin32Error()})");
            }

            ShowWindow(handle, SwShownoActivate);
            return new OffscreenWindow(handle);
        }

        public void Dispose() => DestroyWindow(Handle);
    }
}

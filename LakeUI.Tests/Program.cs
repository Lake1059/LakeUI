using LakeUI;
using System.Diagnostics;
using System.Reflection;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case []:
                case ["--core"]: RunCore(); break;
                case ["--render", "DX11" or "DX12"]: RunRender(args[1]); break;
                case ["--layout", "DX11" or "DX12"]: return RunLayout(args[1]);
                case ["--workers", "DX11" or "DX12"]: RunWorkers(args[1]); break;
                case ["--all", "DX11" or "DX12"]: return RunAll(args[1]);
                case ["--phase-ui-scale", "DX11" or "DX12"]:
                    UIScaleTests.Run(args[1]);
                    MarkdownWorkerTests.RunControls();
                    break;
                case ["--phase-dpi", "DX11" or "DX12"]:
                    ConfigureHighDpi();
                    UIScaleTests.RunDpiLayout(args[1]);
                    DialogLayoutTests.Run(args[1]);
                    UltraDetailListViewTests.RunDragRegions(args[1]);
                    ScrollChromeTests.RunTextBoxPrefix(args[1]);
                    break;
                case ["--startup", var mode] when mode is "DX11" or "DX12" or "DX12-layer" or "native" or "fallback":
                    FirstFrameDisplayTests.Run(mode); break;
                case ["--designer", var mode] when mode is "default" or "DX11" or "DX12" or "runtime":
                    DesignerPreviewTests.Run(mode); break;
                case ["--help"] or ["-h"] or ["--?"]:
                    PrintUsage(); return 0;
                default:
                    PrintUsage(); return 2;
            }
            Console.WriteLine("LakeUI regression checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            LakeUI.Tests
              (no arguments) | --core            Backend-independent cache, batching, lifecycle and layout regressions
              --render DX11|DX12                Rendering quality, GPU presentation, recovery, text scrolling and chrome
              --layout DX11|DX12                UI scale, DPI, dialog, list drag and textbox layout
              --workers DX11|DX12               Background preparation, caches and shadow/chart workers
              --all DX11|DX12                   Run core, render, layout and worker suites
              --startup DX11|DX12|DX12-layer|native|fallback
              --designer default|DX11|DX12|runtime
            """);
    }

    private static void RunCore()
    {
        WindowInitializationTests.RunBackdropBeforeBackendSelection();
        GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D11).GetAwaiter().GetResult();
        GpuCacheBudgetTests.Run();
        UltraDetailListViewTests.Run();
        CheckModernPanelTransparentMode();
        CheckDependencyDirtyMapping();
        RenderingRegression.Run();
        PopupRegressionTests.Run();
        LowCostOptimizationTests.Run();
        RenderBatchRegressionTests.Run();
        ChartCacheRegressionTests.Run();
        RefreshSchedulerThreadTests.RunBatch();
        RefreshSchedulerThreadTests.Run();
    }

    private static void RunRender(string backend)
    {
        var selected = backend == "DX11" ? RenderBackend.Direct3D11 : RenderBackend.Direct3D12;
        GlobalOptions.SetRenderBackendAsync(selected).GetAwaiter().GetResult();
        QualityRegressionTests.Run(backend);
        TabBackdropRegressionTests.Run(backend);
        FrameRecoveryTests.Run(backend);
        if (backend == "DX12") AtlasParallelTests.Run();
        ScrollChromeTests.Run(backend);
    }

    private static int RunLayout(string backend)
    {
        var uiScale = RunIsolated("--phase-ui-scale", backend);
        return uiScale != 0 ? uiScale : RunIsolated("--phase-dpi", backend);
    }

    private static int RunAll(string backend)
    {
        foreach (var suite in new[] { "--core", "--render", "--layout", "--workers" })
        {
            var arguments = suite == "--core" ? new[] { suite } : new[] { suite, backend };
            var result = RunIsolated(arguments);
            if (result != 0) return result;
        }
        return 0;
    }

    private static void ConfigureHighDpi()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
    }

    private static int RunIsolated(params string[] arguments)
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve the current test host.");
        var start = new ProcessStartInfo(processPath) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start an isolated test suite.");
        child.WaitForExit();
        return child.ExitCode;
    }

    private static void RunWorkers(string backend)
    {
        if (backend == "DX11")
        {
            ScrollChromeTests.VerifyBudget();
            MarkdownWorkerTests.Run();
            MarkdownWorkerTests.RunImages();
            TileViewportTests.Run();
            WindowInitializationTests.RunShadowWorker();
            WindowInitializationTests.RunShadowSupersede();
            WindowInitializationTests.RunShadowRaster();
            WindowInitializationTests.RunShadowUpload();
        }
        else
        {
            ScrollChromeTests.RunChartWorker();
        }
        ColorDialogWorkerTests.Run(backend);
        PopupRegressionTests.CheckMenuBackdropBudget(backend);
        ListPrefetchTests.Run(backend);
        WindowInitializationTests.RunShadowRegion(backend);
        if (backend == "DX11") BackdropWorkerTests.Run();
    }
}

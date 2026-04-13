using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

// ============================================================================
// 1. LOGGING INTERFACE - Centralized, injectable logging
// ============================================================================

public interface ILogger
{
    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message);
    void LogDebug(string message);
}

public class ConsoleLogger : ILogger
{
    private readonly object lockObj = new object();

    public void LogInfo(string message)
    {
        lock (lockObj) Console.WriteLine($"[INFO] {DateTime.Now:HH:mm:ss.fff} {message}");
    }

    public void LogWarning(string message)
    {
        lock (lockObj) Console.WriteLine($"[WARN] {DateTime.Now:HH:mm:ss.fff} {message}");
    }

    public void LogError(string message)
    {
        lock (lockObj) Console.ForegroundColor = ConsoleColor.Red;
        lock (lockObj) Console.WriteLine($"[ERROR] {DateTime.Now:HH:mm:ss.fff} {message}");
        lock (lockObj) Console.ResetColor();
    }

    public void LogDebug(string message)
    {
#if DEBUG
        lock (lockObj) Console.WriteLine($"[DEBUG] {DateTime.Now:HH:mm:ss.fff} {message}");
#endif
    }
}

// ============================================================================
// 2. NATIVE INTEROP - Safe P/INVOKE wrapper
// ============================================================================

public class VisionEngineNative
{
    // IMPORTANT: Update DLL path to Release build; never use Debug DLL in production
    private const string DllName = "VisionDay1.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern bool InitEngine([MarshalAs(UnmanagedType.LPStr)] string enginePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe bool Detect(
        byte* rawData,
        int width,
        int height,
        float* outRes,
        int outResSize
    );

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void Cleanup();

    public static bool Init(string enginePath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(enginePath))
        {
            logger.LogError("Engine path is null or empty");
            return false;
        }

        if (!File.Exists(enginePath))
        {
            logger.LogError($"Engine file not found: {enginePath}");
            return false;
        }

        try
        {
            bool result = InitEngine(enginePath);
            if (result)
            {
                logger.LogInfo($"Native engine initialized: {enginePath}");
            }
            else
            {
                logger.LogError("InitEngine returned false");
            }
            return result;
        }
        catch (DllNotFoundException ex)
        {
            logger.LogError($"DLL not found: {DllName} - {ex.Message}");
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            logger.LogError($"Export not found in {DllName}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError($"Failed to initialize engine: {ex}");
            return false;
        }
    }

    public static unsafe bool Detect(byte[] imageData, int width, int height, float[] results, ILogger logger)
    {
        if (imageData == null || imageData.Length == 0)
        {
            logger.LogError("Image data is null or empty");
            return false;
        }

        if (results == null || results.Length < 5)
        {
            logger.LogError("Results buffer must be at least 5 floats");
            return false;
        }

        if (width <= 0 || height <= 0)
        {
            logger.LogError($"Invalid image dimensions: {width}x{height}");
            return false;
        }

        try
        {
            fixed (byte* pData = imageData)
            fixed (float* pRes = results)
            {
                return Detect(pData, width, height, pRes, results.Length);
            }
        }
        catch (Exception ex)
        {
            logger.LogError($"Detection failed: {ex}");
            return false;
        }
    }

    public static void DoCleanup()
    {
        try
        {
            Cleanup();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] Cleanup failed: {ex}");
        }
    }
}

// ============================================================================
// 3. VISION ENGINE WRAPPER - High-level managed interface
// ============================================================================

public class VisionEngine : IDisposable
{
    private readonly ILogger logger;
    private bool initialized;
    private bool disposed;

    public VisionEngine(ILogger logger = null)
    {
        this.logger = logger ?? new ConsoleLogger();
    }

    public bool Initialize(string enginePath)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(VisionEngine));

        if (initialized)
        {
            logger.LogWarning("Engine already initialized");
            return true;
        }

        initialized = VisionEngineNative.Init(enginePath, logger);
        return initialized;
    }

    public bool IsInitialized => initialized && !disposed;

    public unsafe bool Detect(Mat image, float[] results)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(VisionEngine));

        if (!initialized)
        {
            logger.LogError("Engine not initialized. Call Initialize() first.");
            return false;
        }

        if (image == null || image.Empty())
        {
            logger.LogError("Image is null or empty");
            return false;
        }

        if (results == null || results.Length < 5)
        {
            logger.LogError("Results array must be at least 5 floats");
            return false;
        }

        try
        {
            byte[] imageData = image.GetBytes();
            return VisionEngineNative.Detect(imageData, image.Width, image.Height, results, logger);
        }
        catch (Exception ex)
        {
            logger.LogError($"Detection error: {ex}");
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;

        try
        {
            if (initialized)
            {
                VisionEngineNative.DoCleanup();
                logger.LogInfo("Engine cleaned up");
            }
        }
        finally
        {
            initialized = false;
            disposed = true;
            GC.SuppressFinalize(this);
        }
    }

    ~VisionEngine()
    {
        Dispose();
    }
}

// ============================================================================
// 4. BENCHMARK SUITE (Separate from runtime app)
// ============================================================================

public class BenchmarkResult
{
    public double AverageMs { get; set; }
    public double MaxMs { get; set; }
    public double MinMs { get; set; }
    public double StdDevMs { get; set; }
    public double Fps => 1000.0 / AverageMs;
    public int FrameCount { get; set; }
}

public class VisionBenchmark
{
    private readonly VisionEngine engine;
    private readonly ILogger logger;

    public VisionBenchmark(VisionEngine engine, ILogger logger = null)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        this.logger = logger ?? new ConsoleLogger();
    }

    public BenchmarkResult RunBenchmark(Mat testImage, int frameCount = 100, int warmupFrames = 5)
    {
        if (!engine.IsInitialized)
        {
            throw new InvalidOperationException("Engine not initialized");
        }

        logger.LogInfo($"Starting benchmark: {frameCount} frames + {warmupFrames} warmup");

        // Warmup (with gradual ramp-up, not max load)
        for (int i = 0; i < warmupFrames; i++)
        {
            var results = new float[5];
            engine.Detect(testImage, results);
            logger.LogDebug($"Warmup frame {i + 1}");
            Thread.Sleep(50); // Gradual ramp instead of jump to max
        }

        // Actual benchmark
        var timings = new List<double>(frameCount);
        var sw = new Stopwatch();
        var results_bench = new float[5];

        for (int i = 0; i < frameCount; i++)
        {
            sw.Restart();
            bool success = engine.Detect(testImage, results_bench);
            sw.Stop();

            if (!success)
            {
                logger.LogError($"Detection failed at frame {i}");
                break;
            }

            timings.Add(sw.Elapsed.TotalMilliseconds);

            if ((i + 1) % 10 == 0)
            {
                logger.LogInfo($"Progress: {i + 1}/{frameCount} frames");
            }

            // Respect system: don't hammer continuously
            // 30 FPS target = 33ms per frame
            int sleepTime = Math.Max(0, 33 - (int)sw.Elapsed.TotalMilliseconds);
            if (sleepTime > 0)
                Thread.Sleep(sleepTime);
        }

        // Calculate statistics
        double avg = 0, min = double.MaxValue, max = 0;
        foreach (var t in timings)
        {
            avg += t;
            min = Math.Min(min, t);
            max = Math.Max(max, t);
        }
        avg /= timings.Count;

        double variance = 0;
        foreach (var t in timings)
        {
            variance += Math.Pow(t - avg, 2);
        }
        variance /= timings.Count;
        double stddev = Math.Sqrt(variance);

        var result = new BenchmarkResult
        {
            AverageMs = avg,
            MinMs = min,
            MaxMs = max,
            StdDevMs = stddev,
            FrameCount = frameCount
        };

        logger.LogInfo("");
        logger.LogInfo("═══════════════════════════════════════════");
        logger.LogInfo($"Benchmark Results ({frameCount} frames)");
        logger.LogInfo("═══════════════════════════════════════════");
        logger.LogInfo($"  Average:  {avg:F2} ms");
        logger.LogInfo($"  Min:      {min:F2} ms");
        logger.LogInfo($"  Max:      {max:F2} ms (jitter)");
        logger.LogInfo($"  Std Dev:  {stddev:F2} ms");
        logger.LogInfo($"  FPS:      {result.Fps:F1}");
        logger.LogInfo("═══════════════════════════════════════════");
        logger.LogInfo("");

        return result;
    }
}

// ============================================================================
// 5. RUNTIME APPLICATION
// ============================================================================

class Program
{
    static async Task Main(string[] args)
    {
        var logger = new ConsoleLogger();

        // Config (in production: read from appsettings.json or environment variables)
        string enginePath = args.Length > 0 ? args[0] : @"D:\CODE\PYTHON\CodePython\runs\detect\train\weights\best.engine";
        string imgPath = args.Length > 1 ? args[1] : @"D:\img\Img Sema Tech\BackLightPosition12\images\1.2.bmp";
        int benchmarkFrames = args.Length > 2 ? int.Parse(args[2]) : 100; // Default 100, not 3000

        logger.LogInfo("═══════════════════════════════════════════");
        logger.LogInfo("Vision Engine - Production Build");
        logger.LogInfo("═══════════════════════════════════════════");
        logger.LogInfo("");

        // IMPORTANT: DO NOT modify process priority in production
        // It's not "pro", it hurts system responsiveness
        // Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal;

        using (var engine = new VisionEngine(logger))
        {
            // Initialize
            if (!engine.Initialize(enginePath))
            {
                logger.LogError("Failed to initialize vision engine");
                return;
            }

            // Load test image
            using (var mat = Cv2.ImRead(imgPath))
            {
                if (mat.Empty())
                {
                    logger.LogError($"Failed to load image: {imgPath}");
                    return;
                }

                logger.LogInfo($"Image loaded: {mat.Width}x{mat.Height}, {mat.Type()}");

                // Run benchmark
                var benchmark = new VisionBenchmark(engine, logger);
                try
                {
                    var result = benchmark.RunBenchmark(mat, frameCount: benchmarkFrames, warmupFrames: 5);

                    // In production: send metrics to monitoring service
                    // await metricsService.RecordBenchmark(result);
                }
                catch (Exception ex)
                {
                    logger.LogError($"Benchmark failed: {ex}");
                }
            }

            // Engine cleanup happens automatically via Dispose
            logger.LogInfo("Application shutdown");
        }
    }
}

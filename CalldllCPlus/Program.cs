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

    public VisionEngine(ILogger? logger = null)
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

    public unsafe bool Detect(byte[] imageData, int width, int height, float[] results)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(VisionEngine));

        if (!initialized)
        {
            logger.LogError("Engine not initialized. Call Initialize() first.");
            return false;
        }

        if (imageData == null || imageData.Length == 0)
        {
            logger.LogError("Image data is null or empty");
            return false;
        }

        if (results == null || results.Length < 5)
        {
            logger.LogError("Results array must be at least 5 floats");
            return false;
        }

        if (width <= 0 || height <= 0)
        {
            logger.LogError($"Invalid image dimensions: {width}x{height}");
            return false;
        }

        try
        {
            return VisionEngineNative.Detect(imageData, width, height, results, logger);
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
// 4. BUFFER POOL - Reusable image buffers (reduce GC pressure)
// ============================================================================

public class ImageBufferPool : IDisposable
{
    private readonly Stack<byte[]> availableBuffers;
    private readonly int bufferSize;
    private readonly int poolSize;
    private readonly ILogger logger;

    public ImageBufferPool(int width, int height, int channels, int poolSize = 5, ILogger? logger = null)
    {
        this.bufferSize = width * height * channels;
        this.poolSize = poolSize;
        this.logger = logger ?? new ConsoleLogger();
        this.availableBuffers = new Stack<byte[]>(poolSize);

        // Pre-allocate buffers
        for (int i = 0; i < poolSize; i++)
        {
            availableBuffers.Push(new byte[bufferSize]);
        }

        logger.LogInfo($"ImageBufferPool created: {poolSize} buffers × {bufferSize} bytes");
    }

    public byte[] RentBuffer()
    {
        lock (availableBuffers)
        {
            if (availableBuffers.Count > 0)
            {
                return availableBuffers.Pop();
            }
        }

        // Fallback: allocate new if pool empty (shouldn't happen in normal use)
        logger.LogWarning("ImageBufferPool exhausted, allocating new buffer");
        return new byte[bufferSize];
    }

    public void ReturnBuffer(byte[] buffer)
    {
        if (buffer == null || buffer.Length != bufferSize)
            return;

        lock (availableBuffers)
        {
            if (availableBuffers.Count < poolSize)
            {
                availableBuffers.Push(buffer);
            }
        }
    }

    public void Dispose()
    {
        lock (availableBuffers)
        {
            availableBuffers.Clear();
        }
    }
}

// ============================================================================
// 5. BENCHMARK SUITE (Separate from runtime app)
// ============================================================================

public class BenchmarkResult
{
    public double AverageMs { get; set; }
    public double MaxMs { get; set; }
    public double MinMs { get; set; }
    public double StdDevMs { get; set; }
    public double Fps => 1000.0 / AverageMs;
    public int FrameCount { get; set; }
    public double P95Ms { get; set; }  // 95th percentile
    public double P99Ms { get; set; }  // 99th percentile
}

public class VisionBenchmark : IDisposable
{
    private readonly VisionEngine engine;
    private readonly ILogger logger;
    private readonly ImageBufferPool bufferPool;
    private Mat? cachedImage;

    public VisionBenchmark(VisionEngine engine, Mat image, ILogger? logger = null)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        this.logger = logger ?? new ConsoleLogger();
        this.cachedImage = image;

        // Pre-allocate buffer pool
        int step = (int)image.Step();
        int bufferSize = image.Rows * step;
        this.bufferPool = new ImageBufferPool(image.Width, image.Height, image.Channels(), poolSize: 10, logger);
    }

    public BenchmarkResult RunBenchmark(int frameCount = 100, int warmupFrames = 50)
    {
        if (!engine.IsInitialized)
        {
            throw new InvalidOperationException("Engine not initialized");
        }

        if (cachedImage == null || cachedImage.Empty())
        {
            throw new InvalidOperationException("Image is null or empty");
        }

        logger.LogInfo($"Starting benchmark: {frameCount} frames + {warmupFrames} warmup");
        logger.LogInfo("Forcing aggressive GC cleanup before warmup...");

        // AGGRESSIVE GC CLEANUP PHASE (Fix GC pause during benchmark)
        for (int gcCycle = 0; gcCycle < 3; gcCycle++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            System.Threading.Thread.Sleep(50);
        }

        logger.LogInfo("GC cleanup complete, starting extended warmup (GPU kernel JIT compilation)...");

        // EXTENDED WARMUP (50 frames) - Let TensorRT compile all kernels
        for (int i = 0; i < warmupFrames; i++)
        {
            var results = new float[5];
            byte[] buffer = bufferPool.RentBuffer();
            try
            {
                MarshalImageToBuffer(cachedImage, buffer);
                engine.Detect(buffer, cachedImage.Width, cachedImage.Height, results);
            }
            finally
            {
                bufferPool.ReturnBuffer(buffer);
            }

            if (i % 10 == 0)
                logger.LogDebug($"Warmup frame {i + 1}/{warmupFrames}");

            // Gradual ramp instead of immediate full load
            if (i < 10) Thread.Sleep(5);
            else if (i < 30) Thread.Sleep(2);
            // No sleep after frame 30 - GPU at full speed
        }

        logger.LogInfo("Warmup complete. Final GC cleanup before measurement...");

        // FINAL GC CLEANUP before measurement
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        System.Threading.Thread.Sleep(200); // Let system stabilize

        logger.LogInfo("Starting measurement phase (critical section)...");

        // Actual benchmark - NO GC INTERRUPTIONS
        var timings = new List<double>(frameCount);
        var sw = new Stopwatch();
        var results_bench = new float[5];

        for (int i = 0; i < frameCount; i++)
        {
            byte[] buffer = bufferPool.RentBuffer();
            try
            {
                // Critical section: NO allocations, NO GC triggers
                MarshalImageToBuffer(cachedImage, buffer);

                sw.Restart();
                bool success = engine.Detect(buffer, cachedImage.Width, cachedImage.Height, results_bench);
                sw.Stop();

                if (!success)
                {
                    logger.LogError($"Detection failed at frame {i}");
                    break;
                }

                timings.Add(sw.Elapsed.TotalMilliseconds);
            }
            finally
            {
                bufferPool.ReturnBuffer(buffer);
            }

            if ((i + 1) % 10 == 0)
            {
                logger.LogInfo($"Progress: {i + 1}/{frameCount} frames (current: {sw.Elapsed.TotalMilliseconds:F2}ms)");
            }

            // IMPORTANT: Sleep timing to maintain ~30 FPS baseline
            // This prevents GPU thermal throttling and power management issues
            int sleepTime = Math.Max(0, 33 - (int)sw.Elapsed.TotalMilliseconds);
            if (sleepTime > 0)
                Thread.Sleep(sleepTime);
        }

        // Calculate statistics
        timings.Sort();  // For percentile calculation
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

        // Calculate percentiles
        int p95Index = Math.Max(0, (int)(timings.Count * 0.95) - 1);
        int p99Index = Math.Max(0, (int)(timings.Count * 0.99) - 1);
        double p95 = timings[p95Index];
        double p99 = timings[p99Index];

        var result = new BenchmarkResult
        {
            AverageMs = avg,
            MinMs = min,
            MaxMs = max,
            StdDevMs = stddev,
            P95Ms = p95,
            P99Ms = p99,
            FrameCount = frameCount
        };

        logger.LogInfo("");
        logger.LogInfo("╔═══════════════════════════════════════════════════════╗");
        logger.LogInfo("║      BENCHMARK RESULTS (ULTRA-LOW-JITTER MODE)       ║");
        logger.LogInfo("╠═══════════════════════════════════════════════════════╣");
        logger.LogInfo($"║  Total Frames:    {frameCount,-44}║");
        logger.LogInfo($"║  Average Latency: {avg:F2} ms{"",-31}║");
        logger.LogInfo($"║  Min Latency:     {min:F2} ms{"",-31}║");
        logger.LogInfo($"║  Max Latency:     {max:F2} ms{"",-31}║");
        logger.LogInfo($"║  P95 Latency:     {p95:F2} ms (95% < this){"",-13}║");
        logger.LogInfo($"║  P99 Latency:     {p99:F2} ms (99% < this){"",-13}║");
        logger.LogInfo($"║  Std Dev:         {stddev:F2} ms{"",-31}║");
        logger.LogInfo($"║  FPS:             {result.Fps:F1}{"",-42}║");
        logger.LogInfo($"║  Jitter (Max-Min):{max - min:F2} ms{"",-30}║");
        logger.LogInfo($"║  GC Pressure:     {(stddev > 5 ? "HIGH ⚠️" : "LOW ✅"),-43}║");
        logger.LogInfo("╚═══════════════════════════════════════════════════════╝");
        logger.LogInfo("");

        return result;
    }

    private void MarshalImageToBuffer(Mat mat, byte[] buffer)
    {
        int step = (int)mat.Step();
        int size = mat.Rows * step;
        Marshal.Copy(mat.Data, buffer, 0, size);
    }

    public void Dispose()
    {
        bufferPool?.Dispose();
        cachedImage?.Dispose();
    }
}

// ============================================================================
// 6. RUNTIME APPLICATION
// ============================================================================

class Program
{
    static async Task Main(string[] args)
    {
        var logger = new ConsoleLogger();

        // Config
        string enginePath = args.Length > 0 ? args[0] : @"D:\CODE\PYTHON\CodePython\runs\detect\train\weights\best.engine";
        string imgPath = args.Length > 1 ? args[1] : @"D:\img\Img Sema Tech\BackLightPosition12\images\1.2.bmp";
        int benchmarkFrames = args.Length > 2 ? int.Parse(args[2]) : 100;

        logger.LogInfo("╔═══════════════════════════════════════════════════════╗");
        logger.LogInfo("║      Vision Engine - Production Build (World-Class)  ║");
        logger.LogInfo("╚═══════════════════════════════════════════════════════╝");
        logger.LogInfo("");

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

                logger.LogInfo($"Image loaded (original): {mat.Width}x{mat.Height}, {mat.Type()}");

                // Resize to 640x640 for optimal inference
                using (var resizedMat = new Mat())
                {
                    Cv2.Resize(mat, resizedMat, new OpenCvSharp.Size(640, 640));
                    logger.LogInfo($"Image resized to: {resizedMat.Width}x{resizedMat.Height}");

                    // Run benchmark with optimizations
                    using (var benchmark = new VisionBenchmark(engine, resizedMat, logger))
                    {
                        try
                        {
                            var result = benchmark.RunBenchmark(frameCount: benchmarkFrames, warmupFrames: 20);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError($"Benchmark failed: {ex}");
                        }
                    }
                }
            }

            logger.LogInfo("Application shutdown");
        }
    }
}

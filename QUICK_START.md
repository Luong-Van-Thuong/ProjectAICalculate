# QUICK START: Production Vision Pipeline

## 📦 Files Created

```
VisionDay1\
  ├─ VisionDay1.cpp (OLD - problematic)
  └─ VisionDay1_Production.cpp (NEW - enterprise-grade) ⭐
  
CalldllCPlus\
  ├─ Program.cs (OLD - problematic)
  └─ Program_Production.cs (NEW - enterprise-grade) ⭐

Documentation\
  ├─ REFACTORING_GUIDE.md (detailed comparison)
  ├─ ROOT_CAUSE_ANALYSIS.md (why it crashes)
  └─ QUICK_START.md (this file)
```

---

## 🎯 Step 1: Replace C++ DLL

### Option A: Quick Fix (If you want to keep current approach)

**Minimal changes to VisionDay1.cpp:**

1. Add error checking:
```cpp
// At top
#define CHECK_CUDA(call) \
    do { \
        cudaError_t err = (call); \
        if (err != cudaSuccess) { \
            fprintf(stderr, "[CUDA ERROR] %s\n", cudaGetErrorString(err)); \
            return false; \
        } \
    } while (0)

// In InitEngine:
if (!runtime) return false;
if (!engine) return false;
if (!context) return false;

CHECK_CUDA(cudaMalloc(&buffers[0], ...));
CHECK_CUDA(cudaMalloc(&buffers[1], ...));
```

2. Add validation to Detect():
```cpp
void Detect(unsigned char* rawData, int width, int height, float* outRes) {
    if (!rawData || !outRes) return;
    if (width <= 0 || height <= 0) return;
    // ... rest of code
}
```

3. Remove hard-coded 8400:
```cpp
// Query actual output size from engine
int outputVolume = engine->getBindingDimensions(1).volume;

for (int i = 0; i < outputVolume; i++) { ... }
```

---

### Option B: Full Refactor (Recommended)

1. **Copy `VisionDay1_Production.cpp` → VisionDay1.cpp**
   ```powershell
   Copy-Item VisionDay1\VisionDay1_Production.cpp VisionDay1\VisionDay1.cpp -Force
   ```

2. **Rebuild C++ project**
   ```bash
   # In Visual Studio: Build → Build Solution
   # Or command-line:
   msbuild VisionDay1.sln /p:Configuration=Release /p:Platform=x64
   ```

3. **Verify DLL**
   ```powershell
   ls x64\Release\VisionDay1.dll
   # Should show updated timestamp
   ```

---

## 🎯 Step 2: Replace C# Code

### Copy Production Code

```powershell
Copy-Item CalldllCPlus\Program_Production.cs CalldllCPlus\Program.cs -Force
```

### Key Changes:
- ✅ Remove `AboveNormal` priority
- ✅ Add `ILogger` interface
- ✅ Add `VisionBenchmark` class
- ✅ Separate concerns
- ✅ Add validation
- ✅ Use `IDisposable`

---

## 🎯 Step 3: Test

### Run with Default Paths
```powershell
cd CalldllCPlus\bin\Release\net10.0
.\CalldllCPlus.exe
```

### Run with Custom Paths
```powershell
# Usage: CalldllCPlus.exe <enginePath> <imagePath> <benchmarkFrames>
.\CalldllCPlus.exe "D:\best.engine" "D:\test.bmp" 100
```

### Expected Output
```
═══════════════════════════════════════════
Vision Engine - Production Build
═══════════════════════════════════════════

[INFO] 12:34:56.123 Engine loaded successfully from D:\best.engine
[INFO] 12:34:56.234 [TensorRT] Input[0]: images shape=(1, 3, 640, 640) volume=1228800
[INFO] 12:34:56.234 [TensorRT] Output[0]: output0 shape=(1, 6, 8400) volume=50400
[INFO] 12:34:56.345 Image loaded: 1920x1080, CV_8UC3

Starting benchmark: 100 frames + 5 warmup

[DEBUG] 12:34:56.456 Warmup frame 1
[DEBUG] 12:34:56.576 Warmup frame 2
...
[INFO] 12:34:57.234 Progress: 10/100 frames
[INFO] 12:34:57.867 Progress: 20/100 frames
...

═══════════════════════════════════════════
Benchmark Results (100 frames)
═══════════════════════════════════════════
  Average:  9.87 ms
  Min:      9.23 ms
  Max:      15.42 ms (jitter)
  Std Dev:  1.12 ms
  FPS:      101.3
═══════════════════════════════════════════

[INFO] 12:34:59.234 Engine cleaned up
Application shutdown
```

---

## 🔧 Configuration

### Command-Line Arguments

```powershell
# Default (uses hard-coded paths in code)
.\CalldllCPlus.exe

# Custom engine + image
.\CalldllCPlus.exe "D:\models\v8n.engine" "D:\images\test.jpg"

# Custom engine + image + frame count
.\CalldllCPlus.exe "D:\models\v8n.engine" "D:\images\test.jpg" 500
```

### Environment Variables (Future)

```powershell
$env:VISION_ENGINE_PATH = "D:\best.engine"
$env:VISION_TEST_IMAGE = "D:\test.bmp"
$env:VISION_BENCHMARK_FRAMES = "100"

.\CalldllCPlus.exe
```

---

## 🐛 Troubleshooting

### Error: "DLL not found"
```
[ERROR] DLL not found: VisionDay1.dll
```

**Fix:**
1. Ensure C++ DLL is built and in output folder
2. Check path: `CalldllCPlus\bin\Release\net10.0\VisionDay1.dll`
3. In `.csproj`, verify post-build copy:
```xml
<Target Name="UseReleaseCppDll" AfterTargets="Build" 
         Condition="'$(Configuration)' == 'Debug'">
  <Copy SourceFiles="..\x64\Release\VisionDay1.dll"
        DestinationFolder="$(OutputPath)"
        OverwriteReadOnlyFiles="true" />
</Target>
```

---

### Error: "Failed to deserialize CUDA engine"
```
[ERROR] Failed to deserialize CUDA engine from: D:\best.engine
```

**Fix:**
1. Verify engine file exists: `Test-Path "D:\best.engine"`
2. Verify file is valid TensorRT engine:
   ```powershell
   trtexec.exe --loadEngine="D:\best.engine"
   ```
3. Rebuild engine if corrupted

---

### Error: "Binding dimensions mismatch"
```
[ERROR] Engine has no inputs or outputs
```

**Fix:**
1. Verify engine is TensorRT format (not ONNX)
2. Check engine batch size: must be 1 for this code
3. Rebuild engine if needed

---

### Machine Still Resets (Power Protection)

**Symptoms:**
- Machine shuts down mid-benchmark
- Crashes after 1000+ frames
- Only happens under load

**Diagnosis:**
```powershell
# Monitor GPU power in separate terminal
nvidia-smi -l 1
# Watch for: Power Draw > Adapter Capacity

# Check thermal
nvidia-smi -q | Select-String "Temperature"
```

**Solutions** (in order):
1. Reduce benchmark frames: `100` → `50`
2. Upgrade power adapter (if laptop)
3. Ensure good ventilation (if desktop)
4. Update GPU driver: `nvidia-smi --query-gpu=driver_version`

---

### Incorrect Detection Results

**Symptoms:**
- FPS is correct but results are garbage
- Coordinates always same value

**Likely cause:** Output tensor shape mismatch

**Fix:**
1. Print engine info:
```cpp
// In C++, check console output for actual shape:
// [TensorRT] Output[0]: output0 shape=(1, 25200, 80) volume=2016000
```

2. Verify matches your model:
   - YOLOv8: `(1, 6, 8400)` or `(1, 25200, 80)` depending on export
   - YOLOv5: `(1, 3, 80, 80, 85)` or `(1, 25200, 85)`

3. If mismatch, production code **queries at runtime**, so it should work.  
If not, code will print the actual shape in error log.

---

## 📊 Performance Expectations

### Typical FPS by Hardware

| GPU | Input | FPS | Latency |
|-----|-------|-----|---------|
| RTX 3060 | 640x640 | 100-110 | 9-10ms |
| RTX 4080 | 640x640 | 150-160 | 6-7ms |
| RTX 4090 | 640x640 | 200-220 | 4.5-5ms |
| RTX 2060 | 640x640 | 50-60 | 17-20ms |
| Jetson Orin | 640x640 | 30-40 | 25-33ms |

---

## ✅ Pre-Deployment Checklist

- [ ] C++ built in Release mode (not Debug)
- [ ] VisionDay1.dll copied to C# output folder
- [ ] C# references removed `AboveNormal` priority
- [ ] Tested with `100` frames successfully
- [ ] Tested with real engine file (not placeholder)
- [ ] No "DLL not found" errors
- [ ] No CUDA errors in output
- [ ] Machine doesn't reset during benchmark
- [ ] Results are sensible (not all zeros/garbage)
- [ ] Production code handles 500+ frames smoothly

---

## 📚 Next Steps (Advanced)

### 1. Add Async Processing
```csharp
// Overlap inference with preprocess
public async Task<float[]> DetectAsync(Mat image) {
    // Background thread does preprocess
    // Main thread reads results
}
```

### 2. Batch Processing
```cpp
// Process multiple images in parallel
bool DetectBatch(
    unsigned char** imageArray,
    int* widthArray,
    int* heightArray,
    float** resultsArray,
    int batchSize
);
```

### 3. Telemetry
```csharp
// Send metrics to monitoring service
await telemetry.RecordLatency("vision.detect", latencyMs);
await telemetry.RecordFps("vision.fps", fps);
```

### 4. Docker Containerization
```dockerfile
FROM nvidia/cuda:11.8-cudnn8-devel-ubuntu22.04
COPY VisionDay1.dll /app/
COPY CalldllCPlus /app/
ENTRYPOINT ["dotnet", "CalldllCPlus.dll"]
```

---

## 🎓 Learning Resources

**If you want to understand the changes:**

1. **C++ RAII Pattern**: 
   - Read: https://en.cppreference.com/w/cpp/language/raii
   - Why: automatic cleanup, exception-safe

2. **Dependency Injection (C#)**:
   - Read: https://docs.microsoft.com/en-us/dotnet/core/extensions/dependency-injection
   - Why: flexible, testable, mockable

3. **TensorRT Error Handling**:
   - Read: https://docs.nvidia.com/deeplearning/tensorrt/developer-guide/#error-handling
   - Why: mandatory for production

4. **CUDA Error Handling**:
   - Read: https://docs.nvidia.com/cuda/cuda-c-programming-guide/#error-handling
   - Why: GPU is different from CPU (async errors)

---

## 🚀 Summary

| Aspect | Before | After |
|--------|--------|-------|
| **Safety** | 0 error checks | Full validation |
| **Flexibility** | Hard-coded shapes | Dynamic queries |
| **Reliability** | Crashes without message | Clear error logs |
| **Scalability** | Single-threaded unsafe | Singleton + RAII |
| **Debuggability** | Silent failures | Detailed logging |
| **Maintainability** | 200 lines, tight coupling | 500 lines, loose coupling |
| **Enterprise-ready** | No | Yes ✅ |

---

**Questions? Check ROOT_CAUSE_ANALYSIS.md for detailed explanations.**

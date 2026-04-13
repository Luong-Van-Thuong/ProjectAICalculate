#include <iostream>
#include <fstream>
#include <vector>
#include <memory>
#include <stdexcept>
#include <algorithm>
#include <cstring>
#include <NvInfer.h>
#include <cuda_runtime_api.h>
#include <opencv2/opencv.hpp>

using namespace nvinfer1;

// ============================================================================
// 1. CUDA ERROR CHECKING MACRO - Always check CUDA/TensorRT errors
// ============================================================================

#define CHECK_CUDA(call) \
    do { \
        cudaError_t err = (call); \
        if (err != cudaSuccess) { \
            std::cerr << "[CUDA ERROR] " << __FILE__ << ":" << __LINE__ << " " \
                      << cudaGetErrorString(err) << std::endl; \
            throw std::runtime_error(std::string("CUDA Error: ") + cudaGetErrorString(err)); \
        } \
    } while (0)

#define CHECK_TRT(call) \
    do { \
        nvinfer1::ILogger& logger = Logger::getInstance(); \
        if (!(call)) { \
            std::cerr << "[TRT ERROR] " << __FILE__ << ":" << __LINE__ << std::endl; \
            throw std::runtime_error("TensorRT Error"); \
        } \
    } while (0)

// ============================================================================
// 2. LOGGER - Centralized logging
// ============================================================================

class Logger : public ILogger {
private:
    static Logger* instance;
    
public:
    static Logger& getInstance() {
        if (!instance) instance = new Logger();
        return *instance;
    }

    void log(Severity severity, const char* msg) noexcept override {
        const char* severityStr = "";
        switch (severity) {
            case Severity::kINTERNAL_ERROR: severityStr = "[INTERNAL_ERROR]"; break;
            case Severity::kERROR: severityStr = "[ERROR]"; break;
            case Severity::kWARNING: severityStr = "[WARNING]"; break;
            case Severity::kINFO: severityStr = "[INFO]"; break;
            case Severity::kVERBOSE: severityStr = "[VERBOSE]"; break;
        }
        if (severity <= Severity::kWARNING) {
            std::cerr << "[TRT] " << severityStr << " " << msg << std::endl;
        }
    }
};

Logger* Logger::instance = nullptr;

// ============================================================================
// 3. CUDA RESOURCE WRAPPERS - RAII pattern (automatic cleanup)
// ============================================================================

class CudaBuffer {
private:
    void* ptr = nullptr;
    size_t size = 0;

public:
    explicit CudaBuffer(size_t byteSize) : size(byteSize) {
        if (size == 0) throw std::invalid_argument("Buffer size must > 0");
        CHECK_CUDA(cudaMalloc(&ptr, size));
    }

    ~CudaBuffer() {
        if (ptr) {
            cudaFree(ptr);
            ptr = nullptr;
        }
    }

    // Prevent copy
    CudaBuffer(const CudaBuffer&) = delete;
    CudaBuffer& operator=(const CudaBuffer&) = delete;

    // Allow move
    CudaBuffer(CudaBuffer&& other) noexcept : ptr(other.ptr), size(other.size) {
        other.ptr = nullptr;
        other.size = 0;
    }

    CudaBuffer& operator=(CudaBuffer&& other) noexcept {
        if (this != &other) {
            if (ptr) cudaFree(ptr);
            ptr = other.ptr;
            size = other.size;
            other.ptr = nullptr;
            other.size = 0;
        }
        return *this;
    }

    void* get() const { return ptr; }
    size_t getSize() const { return size; }
};

class CudaPinnedBuffer {
private:
    void* ptr = nullptr;
    size_t size = 0;

public:
    explicit CudaPinnedBuffer(size_t byteSize) : size(byteSize) {
        if (size == 0) throw std::invalid_argument("Buffer size must > 0");
        CHECK_CUDA(cudaMallocHost(&ptr, size));
    }

    ~CudaPinnedBuffer() {
        if (ptr) {
            cudaFreeHost(ptr);
            ptr = nullptr;
        }
    }

    CudaPinnedBuffer(const CudaPinnedBuffer&) = delete;
    CudaPinnedBuffer& operator=(const CudaPinnedBuffer&) = delete;

    CudaPinnedBuffer(CudaPinnedBuffer&& other) noexcept : ptr(other.ptr), size(other.size) {
        other.ptr = nullptr;
        other.size = 0;
    }

    CudaPinnedBuffer& operator=(CudaPinnedBuffer&& other) noexcept {
        if (this != &other) {
            if (ptr) cudaFreeHost(ptr);
            ptr = other.ptr;
            size = other.size;
            other.ptr = nullptr;
            other.size = 0;
        }
        return *this;
    }

    void* get() const { return ptr; }
    size_t getSize() const { return size; }

    template<typename T>
    T* getAs() const { return static_cast<T*>(ptr); }
};

class CudaStream {
private:
    cudaStream_t stream = nullptr;

public:
    CudaStream() {
        CHECK_CUDA(cudaStreamCreate(&stream));
    }

    ~CudaStream() {
        if (stream) {
            cudaStreamDestroy(stream);
            stream = nullptr;
        }
    }

    CudaStream(const CudaStream&) = delete;
    CudaStream& operator=(const CudaStream&) = delete;

    cudaStream_t get() const { return stream; }

    void synchronize() const {
        CHECK_CUDA(cudaStreamSynchronize(stream));
    }
};

// ============================================================================
// 4. TILING ENGINE WRAPPER - Dynamic tensor shapes, proper resource management
// ============================================================================

struct TensorInfo {
    int32_t index;
    int64_t volume;
    Dims dims;
    std::string name;
};

class TensorRTEngine {
private:
    std::unique_ptr<IRuntime> runtime;
    std::unique_ptr<ICudaEngine> engine;
    std::unique_ptr<IExecutionContext> context;

    std::vector<TensorInfo> inputTensors;
    std::vector<TensorInfo> outputTensors;

    std::vector<CudaBuffer> deviceBuffers;
    CudaStream cudaStream;

    std::vector<void*> bindingBuffers; // For enqueueV2

    // Preprocess cache (thread-local in production)
    cv::Mat preprocessed;
    cv::Mat channels[3];

public:
    explicit TensorRTEngine(const std::string& enginePath) {
        loadEngine(enginePath);
        queryTensors();
        allocateBuffers();
    }

    ~TensorRTEngine() = default;

    TensorRTEngine(const TensorRTEngine&) = delete;
    TensorRTEngine& operator=(const TensorRTEngine&) = delete;

private:
    void loadEngine(const std::string& enginePath) {
        std::ifstream file(enginePath, std::ios::binary);
        if (!file.good()) {
            throw std::runtime_error("Engine file not found: " + enginePath);
        }

        file.seekg(0, file.end);
        size_t fileSize = file.tellg();
        file.seekg(0, file.beg);

        if (fileSize == 0) {
            throw std::runtime_error("Engine file is empty: " + enginePath);
        }

        std::vector<char> engineData(fileSize);
        file.read(engineData.data(), fileSize);
        file.close();

        Logger& logger = Logger::getInstance();
        runtime.reset(createInferRuntime(logger));
        if (!runtime) {
            throw std::runtime_error("Failed to create TensorRT runtime");
        }

        engine.reset(runtime->deserializeCudaEngine(engineData.data(), fileSize));
        if (!engine) {
            throw std::runtime_error("Failed to deserialize CUDA engine from: " + enginePath);
        }

        context.reset(engine->createExecutionContext());
        if (!context) {
            throw std::runtime_error("Failed to create execution context");
        }

        std::cout << "[TensorRT] Engine loaded successfully from " << enginePath << std::endl;
    }

    void queryTensors() {
        int nbBindings = engine->getNbBindings();

        for (int i = 0; i < nbBindings; ++i) {
            const char* name = engine->getBindingName(i);
            Dims dims = engine->getBindingDimensions(i);
            int64_t volume = 1;
            
            for (int j = 0; j < dims.nbDims; ++j) {
                volume *= dims.d[j];
            }

            TensorInfo info{i, volume, dims, std::string(name ? name : "unknown")};

            if (engine->bindingIsInput(i)) {
                inputTensors.push_back(info);
                std::cout << "[TensorRT] Input[" << i << "]: " << info.name 
                         << " shape=" << formatDims(dims) 
                         << " volume=" << volume << std::endl;
            } else {
                outputTensors.push_back(info);
                std::cout << "[TensorRT] Output[" << i << "]: " << info.name 
                         << " shape=" << formatDims(dims) 
                         << " volume=" << volume << std::endl;
            }
        }

        if (inputTensors.empty() || outputTensors.empty()) {
            throw std::runtime_error("Engine has no inputs or outputs");
        }
    }

    void allocateBuffers() {
        bindingBuffers.resize(engine->getNbBindings());

        for (const auto& tensor : inputTensors) {
            size_t bufferSize = tensor.volume * sizeof(float);
            deviceBuffers.emplace_back(bufferSize);
            bindingBuffers[tensor.index] = deviceBuffers.back().get();
        }

        for (const auto& tensor : outputTensors) {
            size_t bufferSize = tensor.volume * sizeof(float);
            deviceBuffers.emplace_back(bufferSize);
            bindingBuffers[tensor.index] = deviceBuffers.back().get();
        }
    }

    static std::string formatDims(const Dims& dims) {
        std::string result = "(";
        for (int i = 0; i < dims.nbDims; ++i) {
            result += std::to_string(dims.d[i]);
            if (i < dims.nbDims - 1) result += ", ";
        }
        result += ")";
        return result;
    }

public:
    const std::vector<TensorInfo>& getInputTensors() const { return inputTensors; }
    const std::vector<TensorInfo>& getOutputTensors() const { return outputTensors; }

    float* getInputBuffer(int index = 0) {
        if (index < 0 || index >= static_cast<int>(inputTensors.size())) {
            throw std::out_of_range("Invalid input tensor index");
        }
        return static_cast<float*>(
            deviceBuffers[inputTensors[index].index].get()
        );
    }

    float* getOutputBuffer(int index = 0) {
        if (index < 0 || index >= static_cast<int>(outputTensors.size())) {
            throw std::out_of_range("Invalid output tensor index");
        }
        return static_cast<float*>(
            deviceBuffers[outputTensors[index].index].get()
        );
    }

    void detect(const unsigned char* rawData, int width, int height, float* hostOutput) {
        if (!rawData) throw std::invalid_argument("rawData is null");
        if (!hostOutput) throw std::invalid_argument("hostOutput is null");
        if (width <= 0 || height <= 0) {
            throw std::invalid_argument("Invalid image dimensions");
        }

        // ===== PREPROCESSING =====
        const TensorInfo& inputInfo = inputTensors[0];
        
        // Extract input shape from engine (don't hard-code)
        int modelWidth = inputInfo.dims.d[2];   // Assuming NCHW: [1, 3, H, W]
        int modelHeight = inputInfo.dims.d[3];

        cv::Mat img(height, width, CV_8UC3, const_cast<unsigned char*>(rawData));
        cv::resize(img, preprocessed, cv::Size(modelWidth, modelHeight));

        cv::split(preprocessed, channels);

        float* inputBuffer = getInputBuffer(0);
        const int channelSize = modelWidth * modelHeight;

        // Create Mat views into GPU-pinned memory (conceptually)
        // In production: use cudaMallocHost for this
        cv::Mat rDst(modelHeight, modelWidth, CV_32F, inputBuffer);
        cv::Mat gDst(modelHeight, modelWidth, CV_32F, inputBuffer + channelSize);
        cv::Mat bDst(modelHeight, modelWidth, CV_32F, inputBuffer + 2 * channelSize);

        // YOLOv8 expects RGB normalized to [0, 1]
        channels[2].convertTo(rDst, CV_32F, 1.0f / 255.0f);
        channels[1].convertTo(gDst, CV_32F, 1.0f / 255.0f);
        channels[0].convertTo(bDst, CV_32F, 1.0f / 255.0f);

        // ===== INFERENCE =====
        bool success = context->enqueueV2(bindingBuffers.data(), cudaStream.get(), nullptr);
        if (!success) {
            throw std::runtime_error("TensorRT enqueueV2 failed");
        }

        // ===== POST-PROCESSING =====
        cudaStream.synchronize();

        const TensorInfo& outputInfo = outputTensors[0];
        float* outputBuffer = getOutputBuffer(0);

        // Copy output (in production: use cudaMemcpyAsync + pinned memory)
        size_t outputBytes = outputInfo.volume * sizeof(float);
        std::memcpy(hostOutput, outputBuffer, std::min(outputBytes, 
            static_cast<size_t>(5 * sizeof(float))));
    }
};

// ============================================================================
// 5. ENGINE MANAGER - Singleton (thread-safe in production)
// ============================================================================

class VisionEngine {
private:
    static VisionEngine* instance;
    std::unique_ptr<TensorRTEngine> engine;
    bool initialized = false;

public:
    static VisionEngine& getInstance() {
        if (!instance) instance = new VisionEngine();
        return *instance;
    }

    bool init(const std::string& enginePath) {
        if (initialized) {
            std::cerr << "[WARNING] Engine already initialized" << std::endl;
            return true;
        }

        try {
            engine = std::make_unique<TensorRTEngine>(enginePath);
            initialized = true;
            std::cout << "[VisionEngine] Initialization successful" << std::endl;
            return true;
        } catch (const std::exception& e) {
            std::cerr << "[ERROR] Engine initialization failed: " << e.what() << std::endl;
            initialized = false;
            return false;
        }
    }

    bool isInitialized() const { return initialized; }

    void detect(const unsigned char* rawData, int width, int height, float* results) {
        if (!initialized) {
            throw std::runtime_error("Engine not initialized. Call init() first.");
        }
        engine->detect(rawData, width, height, results);
    }

    void cleanup() {
        engine.reset();
        initialized = false;
        std::cout << "[VisionEngine] Cleanup complete" << std::endl;
    }

    ~VisionEngine() {
        cleanup();
    }
};

VisionEngine* VisionEngine::instance = nullptr;

// ============================================================================
// 6. C INTERFACE FOR C# P/INVOKE
// ============================================================================

extern "C"
{
    __declspec(dllexport) bool InitEngine(const char* enginePath)
    {
        try {
            if (!enginePath || enginePath[0] == '\0') {
                std::cerr << "[ERROR] Engine path is null or empty" << std::endl;
                return false;
            }
            return VisionEngine::getInstance().init(enginePath);
        } catch (const std::exception& e) {
            std::cerr << "[FATAL] Unhandled exception in InitEngine: " << e.what() << std::endl;
            return false;
        }
    }

    __declspec(dllexport) bool Detect(
        unsigned char* rawData, 
        int width, 
        int height, 
        float* outRes,
        int outResSize
    )
    {
        try {
            if (!rawData) {
                std::cerr << "[ERROR] rawData is null" << std::endl;
                return false;
            }
            if (!outRes) {
                std::cerr << "[ERROR] outRes is null" << std::endl;
                return false;
            }
            if (outResSize < 5) {
                std::cerr << "[ERROR] outRes buffer too small (need >= 5 floats)" << std::endl;
                return false;
            }
            if (width <= 0 || height <= 0) {
                std::cerr << "[ERROR] Invalid image dimensions: " << width << "x" << height << std::endl;
                return false;
            }

            VisionEngine::getInstance().detect(rawData, width, height, outRes);
            return true;
        } catch (const std::exception& e) {
            std::cerr << "[ERROR] Detection failed: " << e.what() << std::endl;
            return false;
        }
    }

    __declspec(dllexport) void Cleanup()
    {
        try {
            VisionEngine::getInstance().cleanup();
        } catch (const std::exception& e) {
            std::cerr << "[ERROR] Cleanup failed: " << e.what() << std::endl;
        }
    }
}

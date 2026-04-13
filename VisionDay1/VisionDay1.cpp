#include <iostream>
#include <fstream>
#include <vector>
#include <cmath>
#include <NvInfer.h>
#include <cuda_runtime_api.h>
#include <opencv2/opencv.hpp>

using namespace nvinfer1;

// Pre-computed constants (avoid redundant calculations)
constexpr float PI_CONSTANT = 3.14159265359f;
constexpr float DEG_PER_RAD = 180.0f / PI_CONSTANT;

class Logger : public ILogger {
public:
    void log(Severity severity, const char* msg) noexcept override {
        if (severity <= Severity::kERROR) std::cout << "[TRT] " << msg << std::endl;
    }
} gLogger;

// --- GLOBAL RESOURCES (Bản chất là Singleton cho Vision Pipeline) ---
static IRuntime* runtime = nullptr;
static ICudaEngine* engine = nullptr;
static IExecutionContext* context = nullptr;
static void* buffers[2]; // [0]: Input GPU, [1]: Output GPU
static cudaStream_t stream;

static float* hostInputPinned = nullptr;   // Pinned RAM cho Input
static float* hostOutputPinned = nullptr;  // Pinned RAM cho Output

extern "C"
{
    __declspec(dllexport) bool InitEngine(const char* enginePath)
    {
        std::ifstream file(enginePath, std::ios::binary);
        if (!file.good()) return false;

        file.seekg(0, file.end);
        size_t size = file.tellg();
        file.seekg(0, file.beg);
        std::vector<char> engineData(size);
        file.read(engineData.data(), size);

        runtime = createInferRuntime(gLogger);
        engine = runtime->deserializeCudaEngine(engineData.data(), size);
        context = engine->createExecutionContext();

        // 1. Cấp phát VRAM (GPU)
        cudaMalloc(&buffers[0], 1 * 3 * 640 * 640 * sizeof(float));
        cudaMalloc(&buffers[1], 1 * 6 * 8400 * sizeof(float));

        // 2. Cấp phát PINNED MEMORY (RAM) - FIX ROOT CAUSE CỦA 64ms
        // Cấp phát một lần ở đây, không bao giờ malloc lại trong Detect
        cudaMallocHost((void**)&hostInputPinned, 1 * 3 * 640 * 640 * sizeof(float));
        cudaMallocHost((void**)&hostOutputPinned, 1 * 6 * 8400 * sizeof(float));

        cudaStreamCreate(&stream);
        return true;
    }

    __declspec(dllexport) void Detect(unsigned char* rawData, int width, int height, float* outRes)
    {
        // 1. Pre-processing
        cv::Mat img(height, width, CV_8UC3, rawData);
        static cv::Mat resized; // static: tái dùng buffer, không cấp phát lại mỗi frame
        cv::resize(img, resized, cv::Size(640, 640));

        // HWC→CHW + Normalize: dùng cv::split + convertTo (SIMD), ghi thẳng vào pinned memory
        // .at<cv::Vec3b> cũ: 409,600 lần gọi hàm có bounds-check = ~35ms
        // cv::split + convertTo: SIMD vectorized = ~2ms
        static cv::Mat channels[3]; // static: tái dùng buffer mỗi frame
        cv::split(resized, channels);
        const int channelSize = 640 * 640;
        // Tạo Mat view trỏ thẳng vào pinned memory — không tốn thêm bộ nhớ
        cv::Mat rDst(640, 640, CV_32F, hostInputPinned);
        cv::Mat gDst(640, 640, CV_32F, hostInputPinned + channelSize);
        cv::Mat bDst(640, 640, CV_32F, hostInputPinned + 2 * channelSize);
        // YOLOv8: RGB + Normalization — ghi thẳng vào pinned memory, zero extra copy
        channels[2].convertTo(rDst, CV_32F, 1.0 / 255.0); // R
        channels[1].convertTo(gDst, CV_32F, 1.0 / 255.0); // G
        channels[0].convertTo(bDst, CV_32F, 1.0 / 255.0); // B

        // 2. Transfer to GPU & Inference
        cudaMemcpyAsync(buffers[0], hostInputPinned, 3 * channelSize * sizeof(float), cudaMemcpyHostToDevice, stream);
        context->enqueueV2(buffers, stream, nullptr);

        // 3. Post-processing (Copy ngược về Pinned RAM)
        cudaMemcpyAsync(hostOutputPinned, buffers[1], 1 * 6 * 8400 * sizeof(float), cudaMemcpyDeviceToHost, stream);
        cudaStreamSynchronize(stream);

        // OPTIMIZATION: Pre-compute scale factors once instead of per-call
        float rx = (float)width / 640.0f;
        float ry = (float)height / 640.0f;

        // Fused detection: find both cam1 and cam2 in optimized manner
        float maxScore1 = -1.0f, maxScore2 = -1.0f;
        int bestIdx1 = -1, bestIdx2 = -1;
        float* scoreData1 = hostOutputPinned + (4 * 8400);  // class 4 offset
        float* scoreData2 = hostOutputPinned + (5 * 8400);  // class 5 offset

        // Single pass through data for both classes (better cache locality)
        for (int i = 0; i < 8400; i++) {
            float score1 = scoreData1[i];
            float score2 = scoreData2[i];

            if (score1 > maxScore1) {
                maxScore1 = score1;
                bestIdx1 = i;
            }
            if (score2 > maxScore2) {
                maxScore2 = score2;
                bestIdx2 = i;
            }
        }

        // Extract results
        float cx1 = 0.0f, cy1 = 0.0f, cx2 = 0.0f, cy2 = 0.0f;

        if (bestIdx1 != -1) {
            cx1 = hostOutputPinned[0 * 8400 + bestIdx1] * rx;
            cy1 = hostOutputPinned[1 * 8400 + bestIdx1] * ry;
        }

        if (bestIdx2 != -1) {
            cx2 = hostOutputPinned[0 * 8400 + bestIdx2] * rx;
            cy2 = hostOutputPinned[1 * 8400 + bestIdx2] * ry;
        }

        outRes[0] = cx1;
        outRes[1] = cy1;
        outRes[2] = cx2;
        outRes[3] = cy2;

        // OPTIMIZATION: Use pre-computed constant instead of division
        // Avoid: (180.0 / 3.14159265) — compute once at compile-time
        bool hasValidPoints = (bestIdx1 != -1 && bestIdx2 != -1);
        outRes[4] = hasValidPoints 
            ? (float)std::atan2(cy2 - cy1, cx2 - cx1) * DEG_PER_RAD
            : 0.0f;
    }

    __declspec(dllexport) void Cleanup() {
        cudaFree(buffers[0]);
        cudaFree(buffers[1]);
        cudaFreeHost(hostInputPinned);
        cudaFreeHost(hostOutputPinned);
        cudaStreamDestroy(stream);
        if (context) context->destroy();
        if (engine) engine->destroy();
        if (runtime) runtime->destroy();
    }
}
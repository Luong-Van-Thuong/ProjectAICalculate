#include <iostream>
#include <fstream>
#include <vector>
#include <NvInfer.h>
#include <cuda_runtime_api.h>
#include <opencv2/opencv.hpp>

using namespace nvinfer1;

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

        // Tìm cam1 (class 4) và cam2 (class 5)
        auto findBest = [&](int classIdx) -> cv::Point2f {
            float maxScore = -1.0f;
            int bestIdx = -1;
            float* scoreData = hostOutputPinned + (classIdx * 8400);
            for (int i = 0; i < 8400; i++) {
                if (scoreData[i] > maxScore) {
                    maxScore = scoreData[i];
                    bestIdx = i;
                }
            }
            if (bestIdx != -1) {
                float rx = (float)width / 640.0f;
                float ry = (float)height / 640.0f;
                float cx = hostOutputPinned[0 * 8400 + bestIdx] * rx;
                float cy = hostOutputPinned[1 * 8400 + bestIdx] * ry;
                return cv::Point2f(cx, cy);
            }
            return cv::Point2f(0, 0);
            };

        cv::Point2f c1 = findBest(4);
        cv::Point2f c2 = findBest(5);

        outRes[0] = c1.x; outRes[1] = c1.y;
        outRes[2] = c2.x; outRes[3] = c2.y;
        outRes[4] = (c1 != cv::Point2f(0, 0) && c2 != cv::Point2f(0, 0))
            ? (float)(atan2(c2.y - c1.y, c2.x - c1.x) * 180.0 / 3.14159265)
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
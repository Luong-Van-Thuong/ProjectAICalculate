using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;

class Program
{
    [DllImport("VisionDay1.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern bool InitEngine([MarshalAs(UnmanagedType.LPStr)] string enginePath);

    [DllImport("VisionDay1.dll", CallingConvention = CallingConvention.Cdecl)]
    public static unsafe extern void Detect(byte* rawData, int width, int height, float* outRes);

    [DllImport("VisionDay1.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void Cleanup();

    static unsafe void Main()
    {
        // AboveNormal: đủ responsive, không gây CPU+GPU cùng max load làm sập nguồn
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal;

        string enginePath = @"D:\CODE\PYTHON\CodePython\runs\detect\train\weights\best.engine";
        string imgPath = @"D:\img\Img Sema Tech\BackLightPosition12\images\1.2.bmp";

        if (!InitEngine(enginePath)) return;

        using var mat = Cv2.ImRead(imgPath);
        float[] results = new float[5];

        // Warm-up 5 frames - CÓ SLEEP giữa mỗi frame để GPU tăng tải từ từ,
        // tránh power spike đột ngột từ idle→100% làm OCP laptop trip mất điện.
        fixed (float* pRes = results)
        {
            byte* pData = (byte*)mat.Data;
            for (int i = 0; i < 5; i++)
            {
                Detect(pData, mat.Width, mat.Height, pRes);
                System.Threading.Thread.Sleep(100); // 100ms gap để GPU ramp-up từ từ
            }
        }

        Console.WriteLine("--- Starting Stress Test (3000 frames) ---");
        var sw = new Stopwatch();
        var logs = new List<double>(3000);

        fixed (float* pRes = results)
        {
            byte* pImg = (byte*)mat.Data;
            int w = mat.Width;
            int h = mat.Height;

            for (int i = 0; i < 3000; i++)
            {
                sw.Restart();
                Detect(pImg, w, h, pRes);
                sw.Stop();

                logs.Add(sw.Elapsed.TotalMilliseconds);

                // NGHỈ NGƠI: Giới hạn ~30 FPS (33ms/frame) - inference đã nhanh ~10ms nên còn dư 23ms nghỉ
                // Dùng TotalMilliseconds (không phải .Milliseconds) để tính đúng khi inference > 1000ms
                int sleepTime = 33 - (int)sw.Elapsed.TotalMilliseconds;
                if (sleepTime > 0) System.Threading.Thread.Sleep(sleepTime);

                if (i % 500 == 0) Console.WriteLine($"Checkpoint {i}: {sw.Elapsed.TotalMilliseconds:F2}ms");
            }
        }

        // BÁO CÁO ROI
        Console.WriteLine("\n" + new string('=', 50));
        Console.WriteLine($"AVG: {logs.Average():F2} ms");
        Console.WriteLine($"MAX: {logs.Max():F2} ms (JITTER)");
        Console.WriteLine($"MIN: {logs.Min():F2} ms");
        Console.WriteLine($"FPS: {1000 / logs.Average():F0}");
        Console.WriteLine(new string('=', 50));

        Cleanup();
        Console.ReadKey();
    }
}
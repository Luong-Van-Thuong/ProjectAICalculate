using System;
using Xunit;

namespace VisionDay1.Tests.Unit
{
    public class VisionEngineTests
    {
        [Fact]
        [Trait("Category", "Lifecycle")]
        public void Constructor_Works()
        {
            using var engine = new VisionEngine();
            Assert.NotNull(engine);
        }

        [Fact]
        [Trait("Category", "StateManagement")]
        public void IsInitializedBeforeInit()
        {
            using var engine = new VisionEngine();
            Assert.False(engine.IsInitialized);
        }

        [Fact]
        [Trait("Category", "Disposability")]
        public void DisposeMultipleTimes()
        {
            var engine = new VisionEngine();
            engine.Dispose();
            engine.Dispose();
        }

        [Fact]
        [Trait("Category", "Disposability")]
        public void OperationAfterDisposeThrows()
        {
            var engine = new VisionEngine();
            engine.Dispose();
            Assert.Throws<ObjectDisposedException>(() => 
                engine.Initialize(@"D:\test.engine"));
        }
    }

    public class ImageBufferPoolTests
    {
        [Fact(Skip = "Requires production integration")]
        [Trait("Category", "ResourceManagement")]
        public void RentBuffer_Works()
        {
            // Test with actual expected size
            int expectedSize = 640 * 640 * 3;
            using var pool = new ImageBufferPool(640, 640, 3, 2);
            byte[] buffer = pool.RentBuffer();
            Assert.NotNull(buffer);
            Assert.Equal(expectedSize, buffer.Length);
        }

        [Fact(Skip = "Requires production integration")]
        [Trait("Category", "ResourceManagement")]
        public void ReturnBuffer_Works()
        {
            using var pool = new ImageBufferPool(640, 640, 3, 2);
            byte[] buffer1 = pool.RentBuffer();

            // Fill with some data to verify it's the same buffer
            for (int i = 0; i < buffer1.Length; i++) buffer1[i] = 255;

            pool.ReturnBuffer(buffer1);
            byte[] buffer2 = pool.RentBuffer();

            // Should get same buffer instance back
            Assert.Same(buffer1, buffer2);
        }

        [Fact(Skip = "Requires production integration")]
        [Trait("Category", "ThreadSafety")]
        public void ConcurrentOperations_NoDeadlock()
        {
            using var pool = new ImageBufferPool(640, 640, 3, 5);
            var tasks = new System.Collections.Generic.List<System.Threading.Tasks.Task>();
            int errorCount = 0;

            for (int t = 0; t < 5; t++)
            {
                tasks.Add(System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            byte[] buf = pool.RentBuffer();
                            if (buf == null || buf.Length == 0)
                            {
                                System.Threading.Interlocked.Increment(ref errorCount);
                            }
                            pool.ReturnBuffer(buf);
                        }
                    }
                    catch
                    {
                        System.Threading.Interlocked.Increment(ref errorCount);
                    }
                }));
            }

            bool completed = System.Threading.Tasks.Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(10));
            Assert.True(completed);
            Assert.Equal(0, errorCount);
        }
    }
}

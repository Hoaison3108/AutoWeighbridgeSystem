using System;
using AutoWeighbridgeSystem.Services.Protocols;
using Xunit;

namespace AutoWeighbridgeSystem.Tests
{
    public class ScaleProtocolTests
    {
        [Fact]
        public void VishayVT220_StandardFrame_ShouldParseCorrectly()
        {
            var protocol = new VishayVT220protocol();
            var result = protocol.TryExtractFrame("P+031790\r\n");

            Assert.NotNull(result);
            Assert.Equal(31790m, result.Value.Weight);
            Assert.True(result.Value.IsHardwareStable);
        }

        [Fact]
        public void VishayVT220_UnstableFrame_ShouldParseCorrectly()
        {
            var protocol = new VishayVT220protocol();
            var result = protocol.TryExtractFrame("@+025000\r\n");

            Assert.NotNull(result);
            Assert.Equal(25000m, result.Value.Weight);
            Assert.False(result.Value.IsHardwareStable);
        }

        [Fact]
        public void VishayVT220_TrailingIncompleteFrame_ShouldReturnLatestCompletedFrame()
        {
            var protocol = new VishayVT220protocol();
            // Frame P+015000 hoàn chỉnh, nhưng frame sau @+01 chưa đủ 8 ký tự
            var result = protocol.TryExtractFrame("P+015000\r\n@+01");

            Assert.NotNull(result);
            Assert.Equal(15000m, result.Value.Weight);
            Assert.True(result.Value.IsHardwareStable);
            Assert.Equal("\r\n@+01", result.Value.Remainder);
        }

        [Fact]
        public void VishayVT220_MultipleCompletedFrames_ShouldReturnNewest()
        {
            var protocol = new VishayVT220protocol();
            var result = protocol.TryExtractFrame("P+010000\r\n@+020000\r\n");

            Assert.NotNull(result);
            Assert.Equal(20000m, result.Value.Weight);
            Assert.False(result.Value.IsHardwareStable);
        }

        [Fact]
        public void FlintecFT111D_TrailingIncompleteFrame_ShouldReturnLatestCompletedFrame()
        {
            var protocol = new FlintecFT111Dprotocol();
            // Frame 1 hoàn chỉnh (15 ký tự): "i00 16370     0"
            // Frame 2 chỉ mới đến ký tự 'i' hoặc 'i8'
            string buffer = "i00 16370     0\r\ni8";
            var result = protocol.TryExtractFrame(buffer);

            Assert.NotNull(result);
            Assert.Equal(16370m, result.Value.Weight);
            Assert.True(result.Value.IsHardwareStable);
            Assert.Equal("\r\ni8", result.Value.Remainder);
        }
    }
}

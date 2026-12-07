using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Services;
using Xunit;
using Xunit.Abstractions;

namespace TicketShield.UnitTests.Services;

/// <summary>
/// TEST-8.3.3: In-Process Inference Latency Benchmark Under 10k Invocations (Single Model v2 at Gateway)
/// Mục tiêu: Kiểm thử 10.000 lượt suy luận liên tục bằng ONNX v2.0 11D tại Gateway (SLA p99 < 2ms trên CPU).
/// </summary>
public class AntiBotInProcessBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public AntiBotInProcessBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string ResolveGatewayModelV2Path()
    {
        string modelPath = Path.Combine(AppContext.BaseDirectory, "models", "anti_bot_model_v2.onnx");
        if (File.Exists(modelPath)) return modelPath;

        var current = Directory.GetCurrentDirectory();
        for (int i = 0; i < 6; i++)
        {
            var candidate = Path.Combine(current, "src", "TicketShield.AntiBot.Gateway", "models", "anti_bot_model_v2.onnx");
            if (File.Exists(candidate)) return candidate;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        return modelPath;
    }

    [Fact]
    public void Test_8_3_3_InProcess_Inference_Latency_Benchmark_10k_Under_2ms_SLA()
    {
        string modelPath = ResolveGatewayModelV2Path();
        Assert.True(File.Exists(modelPath), $"Không tìm thấy file anti_bot_model_v2.onnx tại {modelPath}");

        var options = Options.Create(new AntiBotScoringOptions
        {
            ModelV2Path = modelPath,
            AllowThreshold = 0.35f,
            BlockThreshold = 0.75f
        });

        using var service = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        var sample = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 150.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 15.0f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 1.0f
        };

        for (int w = 0; w < 50; w++) _ = service.EvaluateV2(sample);

        const int iterations = 10000;
        var latencies = new double[iterations];
        var swTotal = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            _ = service.EvaluateV2(sample);
            latencies[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        swTotal.Stop();

        Array.Sort(latencies);
        double mean = latencies.Average();
        double p99 = latencies[(int)(iterations * 0.99)];
        double rps = iterations / Math.Max(0.001, swTotal.Elapsed.TotalSeconds);

        _output.WriteLine($"Model={modelPath}, Mean={mean:F4}ms, P99={p99:F4}ms, RPS={rps:N1}");

        Assert.True(p99 < 2.0, $"p99 latency ({p99} ms) không nhỏ hơn 2.0 ms");
        Assert.True(mean < 1.0, $"Mean latency ({mean} ms) phải < 1.0 ms đối với In-Process inference");
        Assert.True(rps > 5000, $"Throughput ({rps} rps) phải > 5,000 rps");
    }

    [Fact]
    public void Test_8_3_3_Three_Decision_Tiers_Accuracy()
    {
        string modelPath = ResolveGatewayModelV2Path();
        var options = Options.Create(new AntiBotScoringOptions { ModelV2Path = modelPath });
        using var service = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        // Test 1: Human User (bao gồm DeviceAccountOverlap = 1.0, ActionIntervalStdDev = -1.0 runtime) -> Allow (< 0.35)
        var human = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = -1.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 12.5f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 1.0f
        };
        var resHuman = service.EvaluateV2(human);
        Assert.Equal(AntiBotDecision.Allow.ToString(), resHuman.Decision);
        Assert.True(resHuman.RiskScore < 0.35f);

        // Test 2: Obvious Bot -> Block (>= 0.75)
        var bot = new BotRiskVectorV2
        {
            IsWebDriver = 1.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 10.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 0.6f,
            BurstRate10s = 15.0f,
            ConcurrentHold = 8.0f,
            DeviceAccountOverlap = 1.0f
        };
        var resBot = service.EvaluateV2(bot);
        Assert.Equal(AntiBotDecision.Block.ToString(), resBot.Decision);
        Assert.True(resBot.RiskScore >= 0.75f);

        // Test 3: Power-User / Grey Zone -> Challenge (0.35 <= Score < 0.75)
        var grey = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 95.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 3.5f,
            BurstRate10s = 2.0f,
            ConcurrentHold = 1.0f,
            DeviceAccountOverlap = 0.0f
        };
        var resGrey = service.EvaluateV2(grey);
        Assert.Equal(AntiBotDecision.Challenge.ToString(), resGrey.Decision);
        Assert.True(resGrey.RiskScore >= 0.35f && resGrey.RiskScore < 0.75f);
    }
}

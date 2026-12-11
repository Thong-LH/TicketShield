using System.Text.Json.Serialization;

namespace TicketShield.AntiBot.Gateway.Models;

public class AntiBotScoringOptions
{
    public const string SectionName = "AntiBotScoring";

    // Execution Mode (ML-13.3.4, Jira SCRUM-382) - Chỉ bật Enforce v2 sau khi hiệu chỉnh skew
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AntiBotExecutionMode ExecutionMode { get; set; } = AntiBotExecutionMode.Enforce;

    // Model v1.0 (Baseline 6D)
    public string ModelPath { get; set; } = "models/anti_bot_model.onnx";
    public string InputNodeName { get; set; } = "float_input";
    public string OutputNodeName { get; set; } = "probabilities";
    public float AllowThreshold { get; set; } = 0.35f;
    public float BlockThreshold { get; set; } = 0.75f;
    public int GuardTimeoutMs { get; set; } = 100;

    // Model v2.0 (Epic US-13.3, Jira SCRUM-381)
    public string ModelV2Path { get; set; } = "models/anti_bot_model_v2.onnx";
    public string ModelV2MetadataPath { get; set; } = "models/model_v2_metadata.json";
    public string ModelV2InputNodeName { get; set; } = "float_input";
    public string ModelV2OutputNodeName { get; set; } = "probabilities";
    public string ExpectedV2Sha256 { get; set; } = "39c0d56b08ab890a4832676250c892880a52967cb129bf63cc7f2dc7040a21f5";

    // Shadow Mode Evaluation (Hỗ trợ ML-13.3.4)
    public bool EnableShadowMode { get; set; } = false;
    public bool PrimaryModelIsV2 { get; set; } = true;

    // Asynchronous Structured FPR Logging (ML-13.3.4)
    public bool EnableStructuredFprLogging { get; set; } = true;
    public string StructuredLogPath { get; set; } = "logs/shadow_mode_evaluations_{yyyyMMdd}.jsonl";
    public int LogChannelCapacity { get; set; } = 10000;

    // Security for Hot-Switching API
    public string AdminApiKey { get; set; } = "TicketShield_Secret_Admin_Key_2026!";
}

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WorkOrderSystem.Models
{
    public class LineBotMonitorOptions
    {
        public string ChannelSecret { get; set; } = string.Empty;
        public string ChannelAccessToken { get; set; } = string.Empty;
        public string AdminUserId { get; set; } = string.Empty;
        public string NotifyGroupId { get; set; } = string.Empty;
        public List<string> NotifyUserIds { get; set; } = new List<string>();
        public string GeminiApiKey { get; set; } = string.Empty;
        public string GeminiModel { get; set; } = "gemini-3-flash-preview";
        public bool EnableAiSemanticCheck { get; set; } = true;
        public bool EnableAutoReplyToCustomer { get; set; } = false;
        public List<string> TargetKeywords { get; set; } = new List<string>();
    }

    public class AiAnalysisResult
    {
        [JsonPropertyName("isUrgentOrImportant")]
        public bool IsUrgentOrImportant { get; set; }

        [JsonPropertyName("category")]
        public string Category { get; set; } = "一般訊息";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;
    }
}
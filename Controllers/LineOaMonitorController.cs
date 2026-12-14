using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkOrderSystem.Models;

namespace WorkOrderSystem.Controllers
{
    [ApiController]
    [Route("api/line-monitor")]
    public class LineOaMonitorController : ControllerBase
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly LineBotMonitorOptions _options;
        private readonly ILogger<LineOaMonitorController> _logger;

        public LineOaMonitorController(
            IHttpClientFactory httpClientFactory,
            IOptions<LineBotMonitorOptions> options,
            ILogger<LineOaMonitorController> logger)
        {
            _httpClientFactory = httpClientFactory;
            _options = options.Value;
            _logger = logger;
        }

        [AllowAnonymous]
        [HttpPost("webhook")]
        public async Task<IActionResult> Webhook()
        {
            _logger.LogInformation("[DEBUG-LINE] 收到 Webhook 請求，時間：{Time}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            string rawBody;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
            {
                rawBody = await reader.ReadToEndAsync();
            }

            if (string.IsNullOrWhiteSpace(rawBody))
            {
                _logger.LogWarning("[DEBUG-LINE] 收到空的 Request Body，直接回傳 200 OK。");
                return Ok();
            }

            string secret = _options.ChannelSecret ?? string.Empty;
            string secretPreview = secret.Length >= 4 ? secret[..4] + "****" : "(空值或過短)";
            string? signature = Request.Headers["X-Line-Signature"].FirstOrDefault();

            _logger.LogInformation("[DEBUG-LINE] ChannelSecret 長度：{Len} (前4碼：{Preview}) | Body 長度：{BodyLen} | Header 簽章：{Sig}",
                secret.Length, secretPreview, rawBody.Length, signature ?? "(null)");

            string computedSignature = ComputeLineSignature(rawBody, secret);
            if (!VerifyLineSignature(computedSignature, signature))
            {
                _logger.LogWarning("[DEBUG-LINE] 簽章驗證失敗！本機計算：{Computed} | LINE 傳來：{Received}",
                    computedSignature, signature ?? "(null)");
                return Unauthorized("Invalid signature");
            }

            _logger.LogInformation("[DEBUG-LINE] 簽章驗證成功！");

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessWebhookPayloadAsync(rawBody);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[DEBUG-LINE] 處理 LINE Webhook 背景任務時發生未預期的錯誤。");
                }
            });

            return Ok();
        }

        private async Task ProcessWebhookPayloadAsync(string rawBody)
        {
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            if (!doc.RootElement.TryGetProperty("events", out JsonElement eventsElement) ||
                eventsElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement ev in eventsElement.EnumerateArray())
            {
                string eventType = ev.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";
                if (eventType != "message") continue;

                if (!ev.TryGetProperty("message", out JsonElement messageElement)) continue;

                string messageType = messageElement.TryGetProperty("type", out var mtProp) ? mtProp.GetString() ?? "" : "";
                if (messageType != "text") continue;

                string messageText = messageElement.TryGetProperty("text", out var txtProp) ? txtProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(messageText)) continue;

                string replyToken = ev.TryGetProperty("replyToken", out var rtProp) ? rtProp.GetString() ?? "" : "";

                string sourceType = "user";
                string userId = string.Empty;
                string groupId = string.Empty;
                string roomId = string.Empty;

                if (ev.TryGetProperty("source", out JsonElement sourceElement))
                {
                    sourceType = sourceElement.TryGetProperty("type", out var stProp) ? stProp.GetString() ?? "user" : "user";
                    userId = sourceElement.TryGetProperty("userId", out var uProp) ? uProp.GetString() ?? "" : "";
                    groupId = sourceElement.TryGetProperty("groupId", out var gProp) ? gProp.GetString() ?? "" : "";
                    roomId = sourceElement.TryGetProperty("roomId", out var rProp) ? rProp.GetString() ?? "" : "";
                }

                _logger.LogInformation("[DEBUG-LINE] 收到文字訊息 | 來源：{SourceType} | UserId：{UserId} | GroupId：{GroupId} | 內容：{Text}",
                    sourceType, userId, groupId, messageText);

                // 查詢個人 UserId 或群組 GroupId 的指令
                string trimmedText = messageText.Trim();
                if (trimmedText.Equals("#查詢我的ID", StringComparison.OrdinalIgnoreCase) ||
                    trimmedText.Equals("#查詢群組ID", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(replyToken))
                    {
                        var idInfo = new StringBuilder();
                        idInfo.AppendLine($"您的個人 UserId：\n{userId}");
                        if (!string.IsNullOrEmpty(groupId))
                        {
                            idInfo.AppendLine($"\n此群組的 GroupId：\n{groupId}");
                            idInfo.AppendLine("\n請將此 GroupId 填入 appsettings 的 NotifyGroupId 欄位中。");
                        }
                        else
                        {
                            idInfo.AppendLine("\n請將此 UserId 填入 appsettings 的 NotifyUserIds 清單中。");
                        }
                        await ReplyMessageAsync(replyToken, idInfo.ToString());
                    }
                    continue;
                }

                // 排除「接收告警的內部群組」本身的對話，避免同事在告警群討論時重複觸發 AI 通知
                if (sourceType == "group" &&
                    !string.IsNullOrEmpty(_options.NotifyGroupId) &&
                    string.Equals(groupId, _options.NotifyGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("[DEBUG-LINE] 訊息來自告警通知群組本身，略過分析。");
                    continue;
                }

                // 測試期間暫時註解管理員自我過濾，方便直接用個人 LINE 測試語意辨識
                /*
                if (!string.IsNullOrEmpty(_options.AdminUserId) &&
                    string.Equals(userId, _options.AdminUserId, StringComparison.OrdinalIgnoreCase) &&
                    sourceType == "user")
                {
                    continue;
                }
                */

                List<string> matchedKeywords = _options.TargetKeywords
                    .Where(k => !string.IsNullOrWhiteSpace(k) && messageText.Contains(k, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool shouldNotify = matchedKeywords.Count > 0;
                string aiCategory = matchedKeywords.Count > 0 ? "關鍵字命中" : "一般訊息";
                string aiSummary = string.Empty;

                if (_options.EnableAiSemanticCheck && !string.IsNullOrWhiteSpace(_options.GeminiApiKey))
                {
                    var aiResult = await AnalyzeMessageWithGeminiAsync(messageText, matchedKeywords);
                    if (aiResult != null)
                    {
                        _logger.LogInformation("[DEBUG-LINE] Gemini 分析結果 | 重要：{IsUrgent} | 分類：{Cat} | 摘要：{Sum}",
                            aiResult.IsUrgentOrImportant, aiResult.Category, aiResult.Summary);

                        if (aiResult.IsUrgentOrImportant) shouldNotify = true;
                        if (!string.IsNullOrWhiteSpace(aiResult.Category)) aiCategory = aiResult.Category;
                        if (!string.IsNullOrWhiteSpace(aiResult.Summary)) aiSummary = aiResult.Summary;
                    }
                }

                if (!shouldNotify)
                {
                    _logger.LogInformation("[DEBUG-LINE] 判定為一般訊息，不發送告警通知。");
                    continue;
                }

                string senderName = await GetSenderDisplayNameAsync(sourceType, userId, groupId, roomId);
                string groupName = string.Empty;
                if (sourceType == "group" && !string.IsNullOrEmpty(groupId))
                {
                    groupName = await GetGroupNameAsync(groupId);
                }

                var sb = new StringBuilder();
                sb.AppendLine("🚨 【LINE 官方帳號 AI 監控通知】");
                sb.AppendLine($"⏰ 時間：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"🏷️ 分類：{aiCategory}");

                if (matchedKeywords.Count > 0)
                {
                    sb.AppendLine($"🔑 命中詞：{string.Join("、", matchedKeywords)}");
                }

                if (sourceType == "group")
                {
                    sb.AppendLine($"👥 群組：{groupName}");
                    sb.AppendLine($"👤 發訊人：{senderName}");
                }
                else
                {
                    sb.AppendLine($"👤 客戶名稱：{senderName} (1對1私訊)");
                }

                if (!string.IsNullOrWhiteSpace(aiSummary))
                {
                    sb.AppendLine($"🤖 AI 摘要：{aiSummary}");
                }

                sb.AppendLine("──────────────");
                sb.AppendLine($"💬 原始內容：\n{messageText}");

                string alertMessage = sb.ToString();

                // 1. 發送到指定群組
                if (!string.IsNullOrWhiteSpace(_options.NotifyGroupId))
                {
                    await PushMessageAsync(_options.NotifyGroupId.Trim(), alertMessage, "告警群組");
                }

                // 2. 另外逐一私訊通知清單中的人員（自動去除空白與重複 ID）
                List<string> targetUsers = (_options.NotifyUserIds ?? new List<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // 若未設定任何群組也沒有設定 NotifyUserIds，才退回使用原本的 AdminUserId
                if (targetUsers.Count == 0 &&
                    string.IsNullOrWhiteSpace(_options.NotifyGroupId) &&
                    !string.IsNullOrWhiteSpace(_options.AdminUserId))
                {
                    targetUsers.Add(_options.AdminUserId.Trim());
                }

                foreach (string targetUserId in targetUsers)
                {
                    await PushMessageAsync(targetUserId, alertMessage, $"個人({targetUserId[..Math.Min(6, targetUserId.Length)]}...)");
                }

                if (_options.EnableAutoReplyToCustomer && !string.IsNullOrEmpty(replyToken) && sourceType == "user")
                {
                    string autoReplyText = "您好，系統已收到您的重要訊息並自動通知工程師，我們將儘快為您處理與回覆，謝謝！";
                    await ReplyMessageAsync(replyToken, autoReplyText);
                }
            }
        }

        private static string ComputeLineSignature(string rawBody, string channelSecret)
        {
            if (string.IsNullOrWhiteSpace(channelSecret)) return string.Empty;
            byte[] keyBytes = Encoding.UTF8.GetBytes(channelSecret);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(rawBody);
            using var hmac = new HMACSHA256(keyBytes);
            byte[] hashBytes = hmac.ComputeHash(bodyBytes);
            return Convert.ToBase64String(hashBytes);
        }

        private static bool VerifyLineSignature(string computedSignature, string? signature)
        {
            if (string.IsNullOrWhiteSpace(computedSignature) || string.IsNullOrWhiteSpace(signature)) return false;
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(computedSignature),
                Encoding.UTF8.GetBytes(signature));
        }

        private async Task<string> GetSenderDisplayNameAsync(string sourceType, string userId, string groupId, string roomId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return "未知使用者";
            string requestUrl = sourceType switch
            {
                "group" when !string.IsNullOrEmpty(groupId) => $"https://api.line.me/v2/bot/group/{groupId}/member/{userId}",
                "room" when !string.IsNullOrEmpty(roomId) => $"https://api.line.me/v2/bot/room/{roomId}/member/{userId}",
                _ => $"https://api.line.me/v2/bot/profile/{userId}"
            };

            try
            {
                var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ChannelAccessToken);
                using var response = await client.GetAsync(requestUrl);
                if (!response.IsSuccessStatusCode) return $"使用者({userId[..Math.Min(6, userId.Length)]}...)";

                string json = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("displayName", out JsonElement nameProp))
                {
                    return nameProp.GetString() ?? "未知客戶";
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DEBUG-LINE] 查詢 LINE 使用者名稱失敗");
            }
            return $"使用者({userId[..Math.Min(6, userId.Length)]}...)";
        }

        private async Task<string> GetGroupNameAsync(string groupId)
        {
            if (string.IsNullOrWhiteSpace(groupId)) return "未知群組";
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ChannelAccessToken);
                using var response = await client.GetAsync($"https://api.line.me/v2/bot/group/{groupId}/summary");
                if (!response.IsSuccessStatusCode) return $"群組({groupId[..Math.Min(6, groupId.Length)]}...)";

                string json = await response.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("groupName", out JsonElement nameProp))
                {
                    return nameProp.GetString() ?? "未命名群組";
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DEBUG-LINE] 查詢 LINE 群組名稱失敗");
            }
            return $"群組({groupId[..Math.Min(6, groupId.Length)]}...)";
        }

        private async Task<AiAnalysisResult?> AnalyzeMessageWithGeminiAsync(string customerMessage, List<string> matchedKeywords)
        {
            try
            {
                var handler = new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(15)
                };

                using var client = new HttpClient(handler)
                {
                    DefaultRequestVersion = new Version(1, 1),
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                };

                string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_options.GeminiModel}:generateContent?key={_options.GeminiApiKey}";
                string keywordHint = matchedKeywords.Count > 0 ? $"（已命中關鍵字：{string.Join("、", matchedKeywords)}）" : "（未命中字面關鍵字）";

                string prompt = $@"你是一位弱電工程與自動化科技公司（門禁、監視器、車牌辨識、柵欄機）的 AI 助理。
請分析客戶 LINE 訊息 {keywordHint}，判斷是否屬於故障報修、系統異常、業務詢價或緊急呼叫，輸出 JSON：
{{
  ""isUrgentOrImportant"": true 或 false,
  ""category"": ""故障報修"" 或 ""業務詢價"" 或 ""派工預約"" 或 ""重要諮詢"" 或 ""一般閒聊"",
  ""summary"": ""25字以內摘要客戶核心需求""
}}
客戶訊息：{customerMessage}";

                var requestBody = new
                {
                    contents = new[] { new { parts = new[] { new { text = prompt } } } },
                    generationConfig = new { temperature = 0.1, responseMimeType = "application/json" }
                };

                using var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(url, content);
                string responseJson = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[DEBUG-LINE] Gemini API 呼叫失敗 ({StatusCode})：{Body}", response.StatusCode, responseJson);
                    return null;
                }

                using JsonDocument doc = JsonDocument.Parse(responseJson);
                if (doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) && candidates.GetArrayLength() > 0)
                {
                    var firstCandidate = candidates[0];
                    if (firstCandidate.TryGetProperty("content", out JsonElement contentElem) &&
                        contentElem.TryGetProperty("parts", out JsonElement partsElem) &&
                        partsElem.GetArrayLength() > 0)
                    {
                        string aiText = partsElem[0].GetProperty("text").GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(aiText))
                        {
                            return JsonSerializer.Deserialize<AiAnalysisResult>(aiText, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DEBUG-LINE] 呼叫 Gemini API 失敗");
            }
            return null;
        }

        private async Task PushMessageAsync(string targetId, string messageText, string targetLabel)
        {
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ChannelAccessToken);
                var payload = new { to = targetId, messages = new[] { new { type = "text", text = messageText } } };
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("https://api.line.me/v2/bot/message/push", content);
                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("[DEBUG-LINE] LINE Push 推播至 {TargetLabel} 失敗 ({StatusCode})：{Error}", targetLabel, response.StatusCode, err);
                }
                else
                {
                    _logger.LogInformation("[DEBUG-LINE] LINE Push 推播至 {TargetLabel} 成功！", targetLabel);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DEBUG-LINE] 推播訊息至 {TargetLabel} 失敗", targetLabel);
            }
        }

        private async Task ReplyMessageAsync(string replyToken, string messageText)
        {
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ChannelAccessToken);
                var payload = new { replyToken = replyToken, messages = new[] { new { type = "text", text = messageText } } };
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("https://api.line.me/v2/bot/message/reply", content);
                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("[DEBUG-LINE] LINE Reply 失敗 ({StatusCode})：{Error}", response.StatusCode, err);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DEBUG-LINE] 回覆訊息失敗");
            }
        }
    }
}
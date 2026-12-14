using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using WorkOrderSystem.Data;
using WorkOrderSystem.Models;
using WorkOrderSystem.Services;

namespace WorkOrderSystem.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class WorkOrdersController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly ILogger<WorkOrdersController> _logger;
        private readonly DashboardNotifierService _notifierService;
        private readonly UserManager<AppUser> _userManager;
        private readonly LineNotifyService _lineNotifyService;

        public WorkOrdersController(
            ApplicationDbContext context,
            IConfiguration configuration,
            ILogger<WorkOrdersController> logger,
            DashboardNotifierService notifierService,
            UserManager<AppUser> userManager,
            LineNotifyService lineNotifyService)
        {
            _context = context;
            _configuration = configuration;
            _logger = logger;
            _notifierService = notifierService;
            _userManager = userManager;
            _lineNotifyService = lineNotifyService;
        }

        // GET: api/WorkOrders/list?mode=survey&engineerId=xxxx
        [HttpGet("list")]
        public async Task<ActionResult<IEnumerable<SurveyWorkOrderDto>>> GetWorkOrders(
            [FromQuery] string mode = "survey",
            [FromQuery] string? engineerId = null)
        {
            var query = _context.WorkOrders.AsNoTracking();

            var targetUserId = engineerId;

            if (string.IsNullOrEmpty(targetUserId))
            {
                targetUserId = User.FindFirstValue(ClaimTypes.NameIdentifier)
                               ?? User.FindFirstValue("sub");
            }

            if (string.IsNullOrEmpty(targetUserId))
            {
                return Ok(new List<SurveyWorkOrderDto>());
            }

            query = query.Where(w => w.Assignments.Any(a => a.UserId == targetUserId));

            if (mode == "construction" || mode == "worklog")
            {
                query = query.Where(w => (w.WorkOrderType == "施工" || w.WorkOrderType == "維修") && w.Status != "已完成" && w.Status != "已取消");
            }
            else
            {
                query = query.Where(w => w.WorkOrderType == "報價");
            }

            var orders = await query
                .OrderByDescending(w => w.CreatedAt)
                .Select(w => new SurveyWorkOrderDto
                {
                    Id = w.Id,
                    Title = w.Title,
                    CustomerName = w.CustomerName,
                    Address = w.Address
                })
                .ToListAsync();

            return orders;
        }

        // GET: api/WorkOrders/engineers
        [HttpGet("engineers")]
        public async Task<ActionResult<IEnumerable<EngineerSimpleDto>>> GetEngineers()
        {
            var engineers = await _context.Users
                .AsNoTracking()
                .Where(u => u.IsEngineer || u.IsManager || u.IsSupervisor)
                .OrderBy(u => u.FullName)
                .Select(u => new EngineerSimpleDto
                {
                    Id = u.Id,
                    FullName = u.FullName ?? u.UserName ?? "未知"
                })
                .ToListAsync();

            return Ok(engineers);
        }

        // POST: api/WorkOrders/upload
        [HttpPost("upload")]
        public async Task<IActionResult> UploadSurveyData([FromBody] SurveyUploadDto uploadData)
        {
            if (uploadData == null || uploadData.WorkOrderId == 0) return BadRequest("無效的資料");

            var workOrder = await _context.WorkOrders
                .Include(w => w.Logs)
                .FirstOrDefaultAsync(w => w.Id == uploadData.WorkOrderId);

            if (workOrder == null) return NotFound("找不到工單");

            var uploadsRoot = _configuration["FileStorageSettings:UploadsRootPath"];
            if (string.IsNullOrEmpty(uploadsRoot)) return StatusCode(500, "存檔路徑未設定");

            try
            {
                if (uploadData.UploadMode == "survey" && !string.IsNullOrWhiteSpace(uploadData.Address))
                {
                    if (string.IsNullOrWhiteSpace(workOrder.Address))
                    {
                        workOrder.Address = uploadData.Address;
                    }
                    else if (workOrder.Address != uploadData.Address)
                    {
                        workOrder.SurveyAddress = uploadData.Address;
                    }
                }

                var folderName = uploadData.UploadMode == "construction" ? "施工照片" : "場堪照片";
                var categoryName = uploadData.UploadMode == "construction" ? "施工照片" : "場堪照片";

                var targetDirectory = Path.Combine(uploadsRoot, SanitizeFolderName(workOrder.CustomerName), SanitizeFolderName(workOrder.Title), folderName);
                Directory.CreateDirectory(targetDirectory);

                int savedCount = 0;
                if (uploadData.Photos != null)
                {
                    foreach (var photo in uploadData.Photos)
                    {
                        if (string.IsNullOrEmpty(photo.ImageDataUrl)) continue;

                        string extension = ".jpg";
                        string base64Data = photo.ImageDataUrl;

                        if (base64Data.Contains("data:image/png")) { extension = ".png"; base64Data = base64Data.Replace("data:image/png;base64,", ""); }
                        else if (base64Data.Contains("data:image/jpeg")) { extension = ".jpg"; base64Data = base64Data.Replace("data:image/jpeg;base64,", ""); }
                        else { var parts = base64Data.Split(','); if (parts.Length > 1) base64Data = parts[1]; }

                        var uniqueFileName = $"{Guid.NewGuid()}{extension}";
                        var savePath = Path.Combine(targetDirectory, uniqueFileName);

                        await System.IO.File.WriteAllBytesAsync(savePath, Convert.FromBase64String(base64Data));

                        var dbPath = $"/uploads/{SanitizeFolderName(workOrder.CustomerName)}/{SanitizeFolderName(workOrder.Title)}/{folderName}/{uniqueFileName}".Replace('\\', '/');

                        _context.WorkOrderPhotos.Add(new WorkOrderPhoto
                        {
                            WorkOrderId = workOrder.Id,
                            FilePath = dbPath,
                            Category = categoryName,
                            CustomNote = photo.Notes ?? ""
                        });
                        savedCount++;
                    }
                }

                workOrder.Logs.Add(new WorkOrderLog
                {
                    WorkOrderId = workOrder.Id,
                    OperatorId = workOrder.RequesterId,
                    Action = uploadData.UploadMode == "construction" ? "上傳施工回報" : "上傳場堪資料",
                    Comment = $"App 上傳 {savedCount} 張照片"
                });

                await _context.SaveChangesAsync();
                _notifierService.NotifyUpdate();
                return Ok(new { count = savedCount });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "上傳失敗");
                return StatusCode(500, ex.Message);
            }
        }

        // POST: api/WorkOrders/create-log
        [HttpPost("create-log")]
        public async Task<IActionResult> CreateWorkLogFromSurvey([FromBody] QuickWorkLogUploadDto dto)
        {
            if (dto == null || dto.WorkOrderId <= 0)
            {
                return BadRequest("請選擇有效的工單。");
            }

            if (string.IsNullOrWhiteSpace(dto.Content))
            {
                return BadRequest("請填寫工作內容說明。");
            }

            var workOrder = await _context.WorkOrders
                .Include(w => w.Logs)
                .FirstOrDefaultAsync(w => w.Id == dto.WorkOrderId);

            if (workOrder == null)
            {
                return NotFound("找不到對應的工單。");
            }

            var uploadsRoot = _configuration["FileStorageSettings:UploadsRootPath"];
            if (string.IsNullOrEmpty(uploadsRoot))
            {
                return StatusCode(500, "嚴重錯誤：檔案儲存路徑(NAS)設定遺失，無法上傳照片。");
            }

            try
            {
                var creatorId = dto.CreatorId;
                if (string.IsNullOrEmpty(creatorId))
                {
                    creatorId = User.FindFirstValue(ClaimTypes.NameIdentifier)
                                ?? User.FindFirstValue("sub");
                }

                var participantIds = (dto.ParticipantIds ?? new List<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct()
                    .ToList();

                var workLog = new WorkLog
                {
                    WorkOrderId = dto.WorkOrderId,
                    LogDate = dto.LogDate.Date,
                    TimeSpent = dto.TimeSpent > 0 ? dto.TimeSpent : 8m,
                    Content = dto.Content.Trim(),
                    CustomParticipants = string.IsNullOrWhiteSpace(dto.CustomParticipants) ? null : dto.CustomParticipants.Trim(),
                    CustomParticipantCount = dto.CustomParticipantCount >= 0 ? dto.CustomParticipantCount : 0,
                    CreatedById = creatorId,
                    CreatedAt = DateTime.Now,
                    Participants = participantIds.Select(uid => new WorkLogParticipant { UserId = uid }).ToList()
                };

                _context.WorkLogs.Add(workLog);
                await _context.SaveChangesAsync();

                int savedPhotoCount = 0;
                if (dto.Photos != null && dto.Photos.Any())
                {
                    var customerFolderName = SanitizeFolderName(workOrder.CustomerName);
                    var titleFolderName = SanitizeFolderName(workOrder.Title);
                    var targetDirectory = Path.Combine(uploadsRoot, customerFolderName, titleFolderName, "WorkLogs", workLog.Id.ToString());
                    Directory.CreateDirectory(targetDirectory);

                    foreach (var photo in dto.Photos)
                    {
                        if (string.IsNullOrWhiteSpace(photo.ImageDataUrl)) continue;

                        string extension = ".jpg";
                        string base64Data = photo.ImageDataUrl;

                        if (base64Data.Contains("data:image/png"))
                        {
                            extension = ".png";
                            base64Data = base64Data.Replace("data:image/png;base64,", "");
                        }
                        else if (base64Data.Contains("data:image/jpeg"))
                        {
                            extension = ".jpg";
                            base64Data = base64Data.Replace("data:image/jpeg;base64,", "");
                        }
                        else
                        {
                            var parts = base64Data.Split(',');
                            if (parts.Length > 1) base64Data = parts[1];
                        }

                        var uniqueFileName = $"{Guid.NewGuid()}{extension}";
                        var savePath = Path.Combine(targetDirectory, uniqueFileName);

                        await System.IO.File.WriteAllBytesAsync(savePath, Convert.FromBase64String(base64Data));

                        var dbPath = $"/uploads/{customerFolderName}/{titleFolderName}/WorkLogs/{workLog.Id}/{uniqueFileName}".Replace('\\', '/');
                        var fileNameNote = !string.IsNullOrWhiteSpace(photo.Notes) ? photo.Notes.Trim() : uniqueFileName;

                        _context.WorkLogPhotos.Add(new WorkLogPhoto
                        {
                            WorkLogId = workLog.Id,
                            FileName = fileNameNote,
                            FilePath = dbPath
                        });
                        savedPhotoCount++;
                    }

                    await _context.SaveChangesAsync();
                }

                workOrder.UpdatedAt = DateTime.Now;
                workOrder.Logs.Add(new WorkOrderLog
                {
                    WorkOrderId = workOrder.Id,
                    OperatorId = creatorId,
                    Action = "新增施工日誌",
                    Comment = $"日期：{workLog.LogDate:yyyy-MM-dd}，時數：{workLog.TimeSpent} 小時，照片：{savedPhotoCount} 張",
                    Timestamp = DateTime.Now
                });
                await _context.SaveChangesAsync();

                _notifierService.NotifyUpdate();

                // ✨ 改為發送給所有綁定 LINE 的使用者（所有人）
                await SendQuickLogNotificationAsync(workOrder, workLog, creatorId, participantIds, savedPhotoCount);

                return Ok(new { logId = workLog.Id, count = savedPhotoCount });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "建立快速工作日誌失敗");
                return StatusCode(500, $"建立工作日誌失敗：{ex.Message}");
            }
        }

        private async Task SendQuickLogNotificationAsync(
            WorkOrder workOrder,
            WorkLog workLog,
            string? creatorId,
            List<string> participantIds,
            int photoCount)
        {
            try
            {
                // ✨ 修改此處：移除 (u.IsManager || u.IsSupervisor) 限制，改為抓取所有有 LineUserId 的使用者
                var recipients = await _userManager.Users
                    .Where(u => !string.IsNullOrEmpty(u.LineUserId))
                    .ToListAsync();

                if (!recipients.Any()) return;

                string creatorName = "工程師";
                if (!string.IsNullOrEmpty(creatorId))
                {
                    var creator = await _userManager.FindByIdAsync(creatorId);
                    if (creator != null && !string.IsNullOrEmpty(creator.FullName))
                    {
                        creatorName = creator.FullName;
                    }
                }

                var participantNames = new List<string>();
                if (participantIds.Any())
                {
                    participantNames = await _userManager.Users
                        .Where(u => participantIds.Contains(u.Id))
                        .Select(u => u.FullName ?? u.UserName ?? "未知")
                        .ToListAsync();
                }

                if (!string.IsNullOrWhiteSpace(workLog.CustomParticipants))
                {
                    participantNames.Add($"{workLog.CustomParticipants} (共 {workLog.CustomParticipantCount} 人)");
                }

                var participantsDisplay = participantNames.Any() ? string.Join("、", participantNames) : creatorName;
                var baseUrl = _configuration["ApplicationSettings:BaseUrl"];
                var logsUrl = $"{baseUrl}/workorders/{workOrder.Id}/logs?openExternalBrowser=1";

                var message = $@"【施工日誌新增通知】
{creatorName} 已提交今日施工日誌。

📌 案件編號：#{workOrder.Id:D6}
🏢 客戶名稱：{workOrder.CustomerName}
📝 案件標題：{workOrder.Title}
📅 工作日期：{workLog.LogDate:yyyy-MM-dd}
⏱️ 花費時間：{workLog.TimeSpent:0.##} 小時
👥 參與人員：{participantsDisplay}
📷 附帶照片：{photoCount} 張
📋 工作內容：
{workLog.Content}

👉 查看完整日誌：
{logsUrl}";

                var tasks = recipients.Select(r => _lineNotifyService.SendPushMessageAsync(r.LineUserId, message));
                await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "發送快速施工日誌 LINE 通知失敗");
            }
        }

        private string SanitizeFolderName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Uncategorized";
            var invalidChars = Path.GetInvalidFileNameChars().Concat(Path.GetInvalidPathChars()).ToArray();
            return string.Join("_", name.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries)).Trim();
        }
    }

    public class SurveyWorkOrderDto
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? CustomerName { get; set; }
        public string? Address { get; set; }
    }

    public class EngineerSimpleDto
    {
        public string Id { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
    }

    public class SurveyUploadDto
    {
        public int WorkOrderId { get; set; }
        public string? Address { get; set; }
        public string UploadMode { get; set; } = "survey";
        public List<SurveyPhotoDto> Photos { get; set; } = new();
    }

    public class QuickWorkLogUploadDto
    {
        public int WorkOrderId { get; set; }
        public string? CreatorId { get; set; }
        public DateTime LogDate { get; set; } = DateTime.Today;
        public decimal TimeSpent { get; set; } = 8m;
        public string Content { get; set; } = string.Empty;
        public List<string> ParticipantIds { get; set; } = new();
        public string? CustomParticipants { get; set; }
        public int CustomParticipantCount { get; set; }
        public List<SurveyPhotoDto> Photos { get; set; } = new();
    }

    public class SurveyPhotoDto
    {
        public string ImageDataUrl { get; set; } = string.Empty;
        public string? Notes { get; set; }
    }
}
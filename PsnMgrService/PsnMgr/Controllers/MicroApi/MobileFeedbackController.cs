using PsnMgr.Models;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Security.Claims;
using System.Web.Http;

namespace PsnMgr.Controllers.Api
{
    /// <summary>
    /// 意见反馈（WX_Feedback 工单主表 + WX_FeedbackImage 图片子表）。
    /// 原先前端只在页面里 setTimeout 造工单号、不落库，关闭页面即丢失；
    /// 现改为真实提交：文本 + 最多 3 张图片（dataURL → varbinary）一并入库，
    /// 成功后写入 WX_Message 通知用户工单已受理。
    /// </summary>
    [Authorize, RoutePrefix("api/m/feedback")]
    public class MobileFeedbackController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();
        private int Pid => int.Parse((User as ClaimsPrincipal).Claims.First(c => c.Type == "PersonId").Value);

        private const int MaxImageCount = 3;
        private const int MaxImageBytes = 2 * 1024 * 1024;        // 单张上限 2MB
        private const int MaxTotalImageBytes = 5 * 1024 * 1024;   // 合计上限 5MB
        private const int MinContentLength = 10;

        // ================= 提交反馈 =================
        /// <summary>
        /// 提交意见反馈：body = { feedType, content, contact, images: [dataURL...], scene }
        /// 图片可为空；每张为 data:image/xxx;base64,xxx 或纯 base64。
        /// 返回 { success, ticketNo, msg }，工单号由服务端生成（前端不得自行编造）。
        /// </summary>
        [HttpPost, Route("submit")]
        public IHttpActionResult Submit([FromBody] FeedbackSubmitReq req)
        {
            if (req == null) return Ok(new { success = false, msg = "参数错误" });

            string feedType = Trim(req.feedType);
            string content = Trim(req.content);
            string contact = Trim(req.contact);

            if (feedType.Length == 0) return Ok(new { success = false, msg = "请选择反馈类型" });
            if (content.Length < MinContentLength)
                return Ok(new { success = false, msg = string.Format("问题描述至少{0}个字", MinContentLength) });
            if (contact.Length == 0) return Ok(new { success = false, msg = "请填写联系方式" });

            // 与表结构对齐，超长直接截断（避免 nvarchar 溢出）
            if (feedType.Length > 20) feedType = feedType.Substring(0, 20);
            if (content.Length > 1000) content = content.Substring(0, 1000);
            if (contact.Length > 100) contact = contact.Substring(0, 100);

            // 图片解码 + 体积校验
            var images = new List<byte[]>();
            var imageTypes = new List<string>();
            if (req.images != null && req.images.Count > 0)
            {
                if (req.images.Count > MaxImageCount)
                    return Ok(new { success = false, msg = string.Format("最多上传{0}张图片", MaxImageCount) });

                long total = 0;
                foreach (string item in req.images)
                {
                    if (string.IsNullOrEmpty(item)) continue;
                    byte[] raw;
                    try { raw = DecodeDataUrl(item); }
                    catch { return Ok(new { success = false, msg = "图片格式不正确，无法解析" }); }

                    if (raw.Length == 0) continue;
                    if (raw.Length > MaxImageBytes) return Ok(new { success = false, msg = "单张图片不能超过2MB" });
                    total += raw.Length;
                    if (total > MaxTotalImageBytes) return Ok(new { success = false, msg = "图片总大小不能超过5MB" });
                    images.Add(raw);
                    imageTypes.Add(ContentTypeOf(item));
                }
            }

            // 提交人信息快照：后台按工号/姓名检索更方便，也避免人员信息变更后对不上
            string personNo = null, personName = null, cardNo = null;
            var person = db.ST_Person.FirstOrDefault(p => p.Person_ID == Pid);
            if (person != null)
            {
                personNo = person.Person_No;
                personName = person.Person_Name;
                cardNo = person.Card_No;
            }

            string source = Trim(req.scene).Length > 0 ? Trim(req.scene) : "h5";
            if (source.Length > 10) source = source.Substring(0, 10);

            string ticketNo = "";
            using (var tx = db.Database.BeginTransaction())
            {
                try
                {
                    // 工单号唯一：同一秒并发时可能撞号，撞了重试
                    for (int i = 0; i < 3; i++)
                    {
                        string candidate = NewTicketNo();
                        int exists = db.Database.SqlQuery<int>(
                            "SELECT COUNT(1) FROM WX_Feedback WHERE Ticket_No = @p0",
                            new SqlParameter("@p0", candidate)).FirstOrDefault();
                        if (exists == 0) { ticketNo = candidate; break; }
                    }
                    if (ticketNo.Length == 0)
                    {
                        tx.Rollback();
                        return Ok(new { success = false, msg = "工单号生成失败，请稍后重试" });
                    }

                    db.Database.ExecuteSqlCommand(@"
INSERT INTO WX_Feedback
    (Ticket_No, Person_ID, Person_No, Person_Name, Card_No, Feed_Type, Content, Contact, Image_Count, Status, Source, Create_Time)
VALUES
    (@ticketNo, @personId, @personNo, @personName, @cardNo, @feedType, @content, @contact, @imgCount, 0, @source, GETDATE())",
                        new SqlParameter("@ticketNo", ticketNo),
                        new SqlParameter("@personId", Pid),
                        new SqlParameter("@personNo", DbNull(personNo)),
                        new SqlParameter("@personName", DbNull(personName)),
                        new SqlParameter("@cardNo", DbNull(cardNo)),
                        new SqlParameter("@feedType", feedType),
                        new SqlParameter("@content", content),
                        new SqlParameter("@contact", contact),
                        new SqlParameter("@imgCount", images.Count),
                        new SqlParameter("@source", source));

                    for (int i = 0; i < images.Count; i++)
                    {
                        db.Database.ExecuteSqlCommand(@"
INSERT INTO WX_FeedbackImage (Ticket_No, Seq, Content_Type, Photo, Create_Time)
VALUES (@ticketNo, @seq, @ctype, @photo, GETDATE())",
                            new SqlParameter("@ticketNo", ticketNo),
                            new SqlParameter("@seq", i + 1),
                            new SqlParameter("@ctype", imageTypes[i]),
                            new SqlParameter("@photo", images[i]));
                    }

                    // 消息中心回执：让「处理结果将通过消息中心通知您」这句话成立
                    db.Database.ExecuteSqlCommand(@"
INSERT INTO WX_Message (Person_ID, Msg_Type, Title, Content, Is_Read, Create_Time)
VALUES (@pid, 'system', @title, @content, 0, GETDATE())",
                        new SqlParameter("@pid", Pid),
                        new SqlParameter("@title", "意见反馈已提交"),
                        new SqlParameter("@content", string.Format("您的反馈（工单号 {0}）已受理，处理结果将通过本消息中心通知您。", ticketNo)));

                    tx.Commit();
                }
                catch (Exception ex)
                {
                    try { tx.Rollback(); } catch { /* 事务已回滚 */ }
                    return Ok(new { success = false, msg = "提交失败：" + ex.Message });
                }
            }

            return Ok(new { success = true, ticketNo = ticketNo, msg = "反馈已提交" });
        }

        // ================= 我的反馈 =================
        /// <summary>我的反馈列表（按提交时间倒序，含处理状态与回复内容）</summary>
        [HttpGet, Route("list")]
        public IHttpActionResult List(int page = 1, int size = 20)
        {
            if (page < 1) page = 1;
            if (size < 1 || size > 50) size = 20;
            int start = (page - 1) * size + 1;
            int end = page * size;

            var rows = db.Database.SqlQuery<FeedbackRow>(@"
SELECT * FROM (
    SELECT ID_KEY, Ticket_No, Feed_Type, Content, Contact, Image_Count, CAST(Status AS int) AS Status,
           Reply_Content, Reply_Time, Create_Time,
           ROW_NUMBER() OVER (ORDER BY Create_Time DESC) AS RowNum
    FROM WX_Feedback
    WHERE Person_ID = @p0
) T
WHERE T.RowNum BETWEEN @p1 AND @p2
ORDER BY T.Create_Time DESC",
                new SqlParameter("@p0", Pid),
                new SqlParameter("@p1", start),
                new SqlParameter("@p2", end)).ToList();

            return Ok(rows.Select(x => new
            {
                id = x.ID_KEY.ToString(),
                ticketNo = x.Ticket_No ?? "",
                feedType = x.Feed_Type ?? "",
                content = x.Content ?? "",
                contact = x.Contact ?? "",
                imageCount = x.Image_Count,
                status = x.Status,
                statusText = StatusText(x.Status),
                reply = x.Reply_Content ?? "",
                replyTime = x.Reply_Time.HasValue ? x.Reply_Time.Value.ToString("yyyy-MM-dd HH:mm") : "",
                time = x.Create_Time.ToString("yyyy-MM-dd HH:mm")
            }).ToList());
        }

        // ================= 内部辅助 =================
        /// <summary>工单号：GD + yyyyMMddHHmmss + 3位随机数（19 位，落在 varchar(30) 内）</summary>
        private static string NewTicketNo()
        {
            return "GD" + DateTime.Now.ToString("yyyyMMddHHmmss")
                 + new Random(Guid.NewGuid().GetHashCode()).Next(100, 1000).ToString();
        }

        public static string StatusText(int status)
        {
            switch (status)
            {
                case 1: return "处理中";
                case 2: return "已回复";
                case 3: return "已关闭";
                default: return "待处理";
            }
        }

        private static string Trim(string s) { return (s ?? "").Trim(); }

        private static object DbNull(object v) { return v == null ? (object)DBNull.Value : v; }

        private static byte[] DecodeDataUrl(string dataUrl)
        {
            int idx = dataUrl.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            string base64 = idx >= 0 ? dataUrl.Substring(idx + 7) : dataUrl;
            return Convert.FromBase64String(base64);
        }

        private static string ContentTypeOf(string dataUrl)
        {
            if (dataUrl.StartsWith("data:image/png", StringComparison.OrdinalIgnoreCase)) return "image/png";
            if (dataUrl.StartsWith("data:image/webp", StringComparison.OrdinalIgnoreCase)) return "image/webp";
            if (dataUrl.StartsWith("data:image/gif", StringComparison.OrdinalIgnoreCase)) return "image/gif";
            return "image/jpeg";
        }

        public class FeedbackRow
        {
            public long ID_KEY { get; set; }
            public string Ticket_No { get; set; }
            public string Feed_Type { get; set; }
            public string Content { get; set; }
            public string Contact { get; set; }
            public int Image_Count { get; set; }
            public int Status { get; set; }
            public string Reply_Content { get; set; }
            public DateTime? Reply_Time { get; set; }
            public DateTime Create_Time { get; set; }
        }
    }

    public class FeedbackSubmitReq
    {
        public string feedType { get; set; }
        public string content { get; set; }
        public string contact { get; set; }
        public List<string> images { get; set; }
        public string scene { get; set; }
    }
}

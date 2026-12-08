using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 同步日志：聚合 BS_SyncLog 与既有下发、微信、采集、订餐、门禁流水六类记录。
    /// 各表字段差异大，不做物理合并，按统一视图适配后合并分页。
    /// </summary>
    [RoutePrefix("api/system/logs/sync")]
    public class BsSyncLogsController : ApiController
    {
        private const int MaxSpanDays = 31;

        private static readonly Dictionary<string, string> SourceLabels =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "BS", "BS 任务" },
                { "MOC", "名单下发" },
                { "WX", "微信支付" },
                { "COLLECT", "采集服务" },
                { "ORDER", "订餐订单" },
                { "ACCESS", "门禁流水" }
            };

        /// <summary>GET api/system/logs/sync</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:log:sync", "card:log:view")]
        public IHttpActionResult List(DateTime? begin = null, DateTime? end = null, string source = null, string syncType = null,
            string direction = null, string status = null, string target = null, string taskCode = null, int page = 1, int pageSize = 20)
        {
            var range = QueryRange.Normalize(begin, end, 7, MaxSpanDays);
            if (range.Error != null) return BsApi.BadRequest(range.Error);
            if (page < 1) page = 1;
            if (pageSize <= 0) pageSize = 20;
            if (pageSize > 200) pageSize = 200;

            using (var db = SqlAccess.Open())
            {
                var rows = Query(db, range.Begin, range.End, source);

                if (!string.IsNullOrWhiteSpace(syncType)) rows = rows.Where(r => r.syncType == syncType).ToList();
                if (!string.IsNullOrWhiteSpace(direction)) rows = rows.Where(r => r.direction == direction).ToList();
                if (!string.IsNullOrWhiteSpace(status)) rows = rows.Where(r => r.status == status).ToList();
                if (!string.IsNullOrWhiteSpace(taskCode)) rows = rows.Where(r => r.taskCode == taskCode).ToList();
                if (!string.IsNullOrWhiteSpace(target))
                {
                    var key = target.Trim();
                    rows = rows.Where(r => Contains(r.target, key) || Contains(r.targetKey, key)).ToList();
                }

                var items = rows.Skip((page - 1) * pageSize).Take(pageSize)
                    .Select(r => new
                    {
                        r.source,
                        r.sourceLabel,
                        r.id,
                        r.time,
                        r.taskCode,
                        r.syncType,
                        r.direction,
                        r.target,
                        r.targetKey,
                        r.status,
                        r.elapsed,
                        r.message,
                        r.retryCount,
                        r.traceId,
                        canRetry = r.source == "BS" && r.status == "failed"
                    })
                    .ToList();

                return BsApi.Ok(new { total = rows.Count, items, sources = SourceLabels });
            }
        }

        /// <summary>GET api/system/logs/sync/{source}/{id}：详情，请求与响应按规则脱敏。</summary>
        [HttpGet]
        [Route("{source}/{id:long}")]
        [BsRequire("system:log:sync", "card:log:view")]
        public IHttpActionResult Detail(string source = null, long id = 0)
        {
            using (var db = SqlAccess.Open())
            {
                var row = LoadOne(db, source, id);
                if (row == null) return BsApi.NotFound("同步记录不存在");
                return BsApi.Ok(new
                {
                    row = new
                    {
                        row.source,
                        row.id,
                        row.time,
                        row.taskCode,
                        row.syncType,
                        row.direction,
                        row.target,
                        row.targetKey,
                        row.status,
                        row.elapsed,
                        row.message,
                        row.retryCount,
                        row.traceId,
                        requestBody = LogMask.Apply(row.requestBody),
                        responseBody = LogMask.Apply(row.responseBody)
                    },
                    note = row.source == "BS"
                        ? "BS 任务记录含请求与响应摘要，敏感字段已脱敏。"
                        : "该记录由既有业务表提供，BS 只读展示。"
                });
            }
        }

        /// <summary>POST api/system/logs/sync/{id}/retry：仅对失败且可重试的 BS 任务。</summary>
        [HttpPost]
        [Route("{id:long}/retry")]
        [BsRequire("system:log:sync:retry")]
        public IHttpActionResult Retry(long id = 0)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<SyncLogDto>(
                    @"SELECT 'BS' AS source, ID_KEY AS id, Task_Code AS taskCode, Sync_Type AS syncType, Direction AS direction,
                             Target AS target, Target_Key AS targetKey, Status AS status, Message AS message
                        FROM dbo.BS_SyncLog WHERE ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("同步记录不存在");
                if (row.status != "failed") return BsApi.StateConflict("只有失败的记录才允许重试");

                if (!string.IsNullOrWhiteSpace(row.taskCode))
                {
                    var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SyncLog WHERE Task_Code = @c AND Status = 0",
                        SqlSession.P("@c", row.taskCode));
                    if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40905", "该任务正在执行中，请稍后再试");
                }

                db.Exec(
                    @"INSERT INTO dbo.BS_SyncLog (Task_Code, Sync_Type, Direction, Target, Target_Key, Status, Message, Retry_Count, Trace_ID, Create_Time)
                      VALUES (@code, @type, @dir, @target, @key, 0, @msg, 1, @trace, GETDATE())",
                    SqlSession.P("@code", row.taskCode), SqlSession.P("@type", row.syncType), SqlSession.P("@dir", row.direction),
                    SqlSession.P("@target", row.target), SqlSession.P("@key", row.targetKey),
                    SqlSession.P("@msg", "由记录 " + id + " 重试"), SqlSession.P("@trace", Guid.NewGuid().ToString("N")));

                var newId = Convert.ToInt32(db.Scalar("SELECT MAX(ID_KEY) FROM dbo.BS_SyncLog"));
                db.Exec("UPDATE dbo.BS_SyncLog SET Message = @m, Retry_Count = Retry_Count + 1 WHERE ID_KEY = @id",
                    SqlSession.P("@m", "已重试，新记录 " + newId), SqlSession.P("@id", id));

                ConfigAudit.Write("log", "retry", "syncLog", id.ToString(CultureInfo.InvariantCulture), null, new { newId });
                return BsApi.Ok(new { retryId = newId, sourceId = id }, "已创建重试记录");
            }
        }

        /// <summary>GET api/system/logs/sync/export</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("system:log:sync:export", "card:log:export")]
        public IHttpActionResult Export(DateTime? begin = null, DateTime? end = null, string source = null, string status = null)
        {
            var range = QueryRange.Normalize(begin, end, 7, MaxSpanDays);
            if (range.Error != null) return BsApi.BadRequest(range.Error);

            using (var db = SqlAccess.Open())
            {
                var rows = Query(db, range.Begin, range.End, source);
                if (!string.IsNullOrWhiteSpace(status)) rows = rows.Where(r => r.status == status).ToList();

                var limit = SysConfigStore.GetInt("Export.MaxRows", 50000);
                var truncated = rows.Count > limit;
                var sb = new StringBuilder();
                sb.AppendLine("时间,来源,类型,方向,目标,状态,耗时(ms),说明");
                foreach (var row in rows.Take(limit))
                {
                    sb.AppendLine(string.Join(",",
                        row.time.ToString("yyyy-MM-dd HH:mm:ss"), row.sourceLabel, Escape(row.syncType), Escape(row.direction),
                        Escape(row.targetKey ?? row.target), StatusLabel(row.status),
                        row.elapsed.HasValue ? row.elapsed.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        Escape(LogMask.Apply(row.message))));
                }
                ConfigAudit.Write("log", "export", "syncLog", null, null, new { rowCount = Math.Min(rows.Count, limit) });
                return BsApi.Ok(new
                {
                    fileName = "sync-log-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".csv",
                    content = sb.ToString(),
                    rowCount = Math.Min(rows.Count, limit),
                    truncated
                });
            }
        }

        /* ---------------- 内部 ---------------- */

        private static List<SyncLogDto> Query(SqlSession db, DateTime from, DateTime to, string source)
        {
            var rows = new List<SyncLogDto>();
            var want = new Func<string, bool>(key =>
                string.IsNullOrWhiteSpace(source) || string.Equals(source, key, StringComparison.OrdinalIgnoreCase));

            if (want("BS"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'BS' AS source, ID_KEY AS id, Create_Time AS time, Task_Code AS taskCode, Sync_Type AS syncType,
                             Direction AS direction, Target AS target, Target_Key AS targetKey,
                             CASE Status WHEN 0 THEN 'pending' WHEN 1 THEN 'success' WHEN 2 THEN 'failed' WHEN 3 THEN 'partial' ELSE 'running' END AS status,
                             Elapsed AS elapsed, Message AS message, Retry_Count AS retryCount, Trace_ID AS traceId,
                             Request_Body AS requestBody, Response_Body AS responseBody
                        FROM dbo.BS_SyncLog WHERE Create_Time >= @b AND Create_Time < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }
            if (want("MOC"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'MOC' AS source, ID_KEY AS id, upload_time AS time, NULL AS taskCode, 'person' AS syncType,
                             'down' AS direction, moc_no AS target, CAST(person_id AS VARCHAR(50)) AS targetKey,
                             CASE state WHEN 1 THEN 'success' WHEN -1 THEN 'failed' ELSE 'running' END AS status,
                             NULL AS elapsed, err_msg AS message, 0 AS retryCount, NULL AS traceId,
                             NULL AS requestBody, NULL AS responseBody
                        FROM dbo.st_moc_upload_name_log WHERE upload_time >= @b AND upload_time < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }
            if (want("WX"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'WX' AS source, ID_KEY AS id, Create_Time AS time, NULL AS taskCode, 'wechat' AS syncType,
                             'callback' AS direction, Api_Url AS target, CAST(Person_ID AS VARCHAR(50)) AS targetKey,
                             CASE WHEN Success = 1 THEN 'success' ELSE 'failed' END AS status,
                             Elapsed AS elapsed, LEFT(Response_Body, 200) AS message, 0 AS retryCount, NULL AS traceId,
                             Request_Body AS requestBody, Response_Body AS responseBody
                        FROM dbo.WX_ApiLog WHERE Create_Time >= @b AND Create_Time < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }
            if (want("COLLECT"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'COLLECT' AS source, Id_Key AS id, Log_DateTime AS time, NULL AS taskCode, 'collect' AS syncType,
                             'collect' AS direction, NULL AS target, NULL AS targetKey, 'unknown' AS status,
                             NULL AS elapsed, Log_Msg AS message, 0 AS retryCount, NULL AS traceId,
                             NULL AS requestBody, NULL AS responseBody
                        FROM dbo.XF_CollectLog WHERE Log_DateTime >= @b AND Log_DateTime < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }
            if (want("ORDER"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'ORDER' AS source, ID_KEY AS id, Order_Time AS time, NULL AS taskCode, 'order' AS syncType,
                             'down' AS direction, Moc_No_DC AS target, Order_No AS targetKey,
                             CASE WHEN Data_Type >= 2 THEN 'success' ELSE 'running' END AS status,
                             NULL AS elapsed, Remark AS message, 0 AS retryCount, NULL AS traceId,
                             NULL AS requestBody, NULL AS responseBody
                        FROM dbo.DC_OrderDataLog WHERE Order_Time >= @b AND Order_Time < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }
            if (want("ACCESS"))
            {
                rows.AddRange(db.Query<SyncLogDto>(
                    @"SELECT 'ACCESS' AS source, ID_Key AS id, Create_Date AS time, NULL AS taskCode, 'access' AS syncType,
                             'auth' AS direction, Ctrl_No + '-' + CAST(Door_No AS VARCHAR(10)) AS target,
                             Person_No AS targetKey,
                             CASE WHEN ResultCode = 3 THEN 'success' ELSE 'failed' END AS status,
                             NULL AS elapsed, EventType AS message, 0 AS retryCount, NULL AS traceId,
                             NULL AS requestBody, NULL AS responseBody
                        FROM dbo.ST_TrafficLog2201 WHERE Create_Date >= @b AND Create_Date < @e",
                    SqlSession.P("@b", from), SqlSession.P("@e", to)));
            }

            foreach (var row in rows)
            {
                string label;
                row.sourceLabel = SourceLabels.TryGetValue(row.source, out label) ? label : row.source;
            }

            return rows.OrderByDescending(r => r.time).ThenByDescending(r => r.id).ToList();
        }

        private static SyncLogDto LoadOne(SqlSession db, string source, long id)
        {
            var key = (source ?? string.Empty).Trim().ToUpperInvariant();
            switch (key)
            {
                case "BS":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'BS' AS source, ID_KEY AS id, Create_Time AS time, Task_Code AS taskCode, Sync_Type AS syncType,
                                 Direction AS direction, Target AS target, Target_Key AS targetKey,
                                 CASE Status WHEN 0 THEN 'pending' WHEN 1 THEN 'success' WHEN 2 THEN 'failed' WHEN 3 THEN 'partial' ELSE 'running' END AS status,
                                 Elapsed AS elapsed, Message AS message, Retry_Count AS retryCount, Trace_ID AS traceId,
                                 Request_Body AS requestBody, Response_Body AS responseBody
                            FROM dbo.BS_SyncLog WHERE ID_KEY = @id", SqlSession.P("@id", id));
                case "WX":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'WX' AS source, ID_KEY AS id, Create_Time AS time, NULL AS taskCode, 'wechat' AS syncType,
                                 'callback' AS direction, Api_Url AS target, CAST(Person_ID AS VARCHAR(50)) AS targetKey,
                                 CASE WHEN Success = 1 THEN 'success' ELSE 'failed' END AS status,
                                 Elapsed AS elapsed, LEFT(Response_Body, 200) AS message, 0 AS retryCount, NULL AS traceId,
                                 Request_Body AS requestBody, Response_Body AS responseBody
                            FROM dbo.WX_ApiLog WHERE ID_KEY = @id", SqlSession.P("@id", id));
                case "MOC":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'MOC' AS source, ID_KEY AS id, upload_time AS time, NULL AS taskCode, 'person' AS syncType,
                                 'down' AS direction, moc_no AS target, CAST(person_id AS VARCHAR(50)) AS targetKey,
                                 CASE state WHEN 1 THEN 'success' WHEN -1 THEN 'failed' ELSE 'running' END AS status,
                                 NULL AS elapsed, err_msg AS message, 0 AS retryCount, NULL AS traceId,
                                 NULL AS requestBody, NULL AS responseBody
                            FROM dbo.st_moc_upload_name_log WHERE ID_KEY = @id", SqlSession.P("@id", id));
                case "COLLECT":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'COLLECT' AS source, Id_Key AS id, Log_DateTime AS time, NULL AS taskCode, 'collect' AS syncType,
                                 'collect' AS direction, NULL AS target, NULL AS targetKey, 'unknown' AS status,
                                 NULL AS elapsed, Log_Msg AS message, 0 AS retryCount, NULL AS traceId,
                                 NULL AS requestBody, NULL AS responseBody
                            FROM dbo.XF_CollectLog WHERE Id_Key = @id", SqlSession.P("@id", id));
                case "ORDER":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'ORDER' AS source, ID_KEY AS id, Order_Time AS time, NULL AS taskCode, 'order' AS syncType,
                                 'down' AS direction, Moc_No_DC AS target, Order_No AS targetKey,
                                 CASE WHEN Data_Type >= 2 THEN 'success' ELSE 'running' END AS status,
                                 NULL AS elapsed, Remark AS message, 0 AS retryCount, NULL AS traceId,
                                 NULL AS requestBody, NULL AS responseBody
                            FROM dbo.DC_OrderDataLog WHERE ID_KEY = @id", SqlSession.P("@id", id));
                case "ACCESS":
                    return db.QuerySingle<SyncLogDto>(
                        @"SELECT 'ACCESS' AS source, ID_Key AS id, Create_Date AS time, NULL AS taskCode, 'access' AS syncType,
                                 'auth' AS direction, Ctrl_No + '-' + CAST(Door_No AS VARCHAR(10)) AS target,
                                 Person_No AS targetKey, CASE WHEN ResultCode = 3 THEN 'success' ELSE 'failed' END AS status,
                                 NULL AS elapsed, EventType AS message, 0 AS retryCount, NULL AS traceId,
                                 NULL AS requestBody, NULL AS responseBody
                            FROM dbo.ST_TrafficLog2201 WHERE ID_Key = @id", SqlSession.P("@id", id));
                default:
                    return null;
            }
        }

        private static string StatusLabel(string status)
        {
            switch (status)
            {
                case "pending": return "待执行";
                case "success": return "成功";
                case "failed": return "失败";
                case "running": return "进行中";
                case "partial": return "部分成功";
                default: return "未知";
            }
        }

        private static bool Contains(string text, string key)
        {
            return (text ?? string.Empty).IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Contains(',') || text.Contains('"') ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }
    }
}

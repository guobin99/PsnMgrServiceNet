using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Web.Http;
using Newtonsoft.Json;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 日志归档：把超过保留期的 BS 侧日志先复制到归档表再删除主表记录，并留下 BS_MaintJob 作业记录。
    /// 只迁移不丢数据；CS 的 ST_SysLog / ST_OptLog 不参与归档（由 CS 清理策略负责）。
    /// 系统管理与卡务维护两个入口共用本接口，与 NetCore 版 LogArchiveController 同名同契约。
    /// </summary>
    [RoutePrefix("api/system/logs/archive")]
    public class BsLogArchiveController : ApiController
    {
        private static readonly Dictionary<string, string> NameMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "OPER", "操作日志" },
                { "LOGIN", "登录日志" },
                { "SYNC", "同步日志" },
                { "SYSTEM", "系统日志" }
            };

        /// <summary>GET api/system/logs/archive/policy：保留期、上次归档时间与在线/归档行数。</summary>
        [HttpGet]
        [Route("policy")]
        [BsRequire("system:log:system", "system:maintain:view", "card:log:view")]
        public IHttpActionResult Policy()
        {
            using (var db = SqlAccess.Open())
            {
                var rows = db.QueryRows(
                    @"SELECT Log_Type, Retain_Days, Archive_Enabled, Last_Archive_Time
                        FROM dbo.BS_LogPolicy ORDER BY Log_Type");

                var items = new List<object>();
                foreach (var row in rows)
                {
                    var type = ReportUtil.Text(ReportUtil.Val(row, "Log_Type"));
                    var days = ReportUtil.Int(ReportUtil.Val(row, "Retain_Days"));
                    string logName;
                    if (!NameMap.TryGetValue(type, out logName)) logName = type;

                    var enabledText = ReportUtil.Text(ReportUtil.Val(row, "Archive_Enabled"));
                    var lastArchive = ReportUtil.Val(row, "Last_Archive_Time");

                    items.Add(new
                    {
                        logType = type,
                        logName,
                        retainDays = days,
                        retainMonths = days / 30,
                        archiveEnabled = string.Equals(enabledText, "True", StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(enabledText, "1", StringComparison.OrdinalIgnoreCase),
                        lastArchiveTime = lastArchive == null || lastArchive is DBNull
                            ? (string)null
                            : Convert.ToDateTime(lastArchive).ToString("yyyy-MM-dd HH:mm:ss"),
                        onlineRows = OnlineRows(db, type),
                        archiveRows = ArchiveRows(db, type),
                        archiveTable = ArchiveTable(type)
                    });
                }

                return BsApi.Ok(new
                {
                    items,
                    batchSize = 10000,
                    scheduleHint = "默认每月 1 日 03:30 由调度任务 LOG_ARCHIVE 执行，可在系统参数中关闭"
                });
            }
        }

        /// <summary>
        /// POST api/system/logs/archive：立即执行一次归档并建 archive 作业留痕。
        /// 与备份/清理/结算互斥：有运行中作业时返回 40913；dryRun=true 只统计不写库。
        /// </summary>
        [HttpPost]
        [Route("")]
        [BsRequire("system:maintain:execute", "card:log:export")]
        public IHttpActionResult Run(string domain = null, bool dryRun = false)
        {
            using (var db = SqlAccess.Open())
            {
                if (!dryRun)
                {
                    var busy = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
                    if (busy > 0)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40913", "有作业正在执行，请等待完成后再归档");
                }

                var isCard = string.Equals(domain, "card", StringComparison.OrdinalIgnoreCase);
                var jobId = 0;
                if (!dryRun)
                {
                    jobId = CreateJob(db, "archive", "日志归档", new
                    {
                        domain = isCard ? "card" : "system",
                        batchSize = 10000,
                        trigger = "manual"
                    });
                    db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 10 WHERE Job_ID = @id",
                        SqlSession.P("@id", jobId));
                }

                try
                {
                    var beforeOper = OnlineRows(db, "OPER");
                    var beforeLogin = OnlineRows(db, "LOGIN");
                    var beforeSync = OnlineRows(db, "SYNC");

                    var moved = BsLogArchiver.Run(db);

                    var afterOper = OnlineRows(db, "OPER");
                    var afterLogin = OnlineRows(db, "LOGIN");
                    var afterSync = OnlineRows(db, "SYNC");

                    var detail = new
                    {
                        oper = Math.Max(0, beforeOper - afterOper),
                        login = Math.Max(0, beforeLogin - afterLogin),
                        sync = Math.Max(0, beforeSync - afterSync)
                    };

                    if (!dryRun)
                    {
                        WriteStep(db, jobId, "ARCHIVE",
                            "迁移 " + moved + " 行（操作 " + detail.oper + "、登录 " + detail.login + "、同步 " + detail.sync + "）",
                            moved);
                        db.Exec(
                            @"UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m
                               WHERE Job_ID = @id",
                            SqlSession.P("@m", Truncate("归档完成，迁移 " + moved + " 行", 1000)),
                            SqlSession.P("@id", jobId));
                        ConfigAudit.Write(isCard ? "card.log" : "system", "archive", "log", null, null,
                            new { jobId, moved });
                    }

                    return BsApi.Ok(new
                    {
                        jobId,
                        moved,
                        detail,
                        before = new { oper = beforeOper, login = beforeLogin, sync = beforeSync },
                        after = new { oper = afterOper, login = afterLogin, sync = afterSync },
                        dryRun
                    }, "已归档 " + moved + " 行");
                }
                catch (Exception ex)
                {
                    if (!dryRun)
                    {
                        db.Exec(
                            @"UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m
                               WHERE Job_ID = @id",
                            SqlSession.P("@m", Truncate(ex.Message, 1000)),
                            SqlSession.P("@id", jobId));
                        WriteStep(db, jobId, "FAIL", ex.Message, null);
                    }
                    return BsApi.Fail(HttpStatusCode.InternalServerError, "40922", "归档失败：" + ex.Message);
                }
            }
        }

        /* ---------------- 内部 ---------------- */

        private static string ArchiveTable(string logType)
        {
            switch ((logType ?? string.Empty).ToUpperInvariant())
            {
                case "OPER": return "BS_OperLogArchive";
                case "LOGIN": return "BS_LoginLogArchive";
                case "SYNC": return "BS_SyncLogArchive";
                default: return string.Empty;
            }
        }

        private static string OnlineTable(string logType)
        {
            switch ((logType ?? string.Empty).ToUpperInvariant())
            {
                case "OPER": return "BS_OperLog";
                case "LOGIN": return "BS_LoginLog";
                case "SYNC": return "BS_SyncLog";
                default: return string.Empty;
            }
        }

        private static int OnlineRows(SqlSession db, string logType)
        {
            var table = OnlineTable(logType);
            if (table.Length == 0) return 0;
            var exists = db.ScalarInt(
                "SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END",
                SqlSession.P("@t", "dbo." + table));
            if (exists == 0) return 0;
            return db.ScalarInt("SELECT COUNT(1) FROM dbo." + table);
        }

        private static int ArchiveRows(SqlSession db, string logType)
        {
            var table = ArchiveTable(logType);
            if (table.Length == 0) return 0;
            var exists = db.ScalarInt(
                "SELECT CASE WHEN OBJECT_ID(@t, 'U') IS NULL THEN 0 ELSE 1 END",
                SqlSession.P("@t", "dbo." + table));
            if (exists == 0) return 0;
            return db.ScalarInt("SELECT COUNT(1) FROM dbo." + table);
        }

        private static int CreateJob(SqlSession db, string jobType, string jobName, object parameters)
        {
            var json = JsonConvert.SerializeObject(parameters);
            db.Exec(
                @"INSERT INTO dbo.BS_MaintJob (Job_Type, Job_Name, Params_Json, Status, Progress, Create_User, Create_Time, Trace_ID)
                  VALUES (@type, @name, @json, 0, 0, @user, GETDATE(), @trace)",
                SqlSession.P("@type", jobType), SqlSession.P("@name", Truncate(jobName, 100)),
                SqlSession.P("@json", json), SqlSession.P("@user", BsIdentity.CurrentUserNo()),
                SqlSession.P("@trace", Guid.NewGuid().ToString("N")));
            return Convert.ToInt32(db.Scalar("SELECT MAX(Job_ID) FROM dbo.BS_MaintJob"));
        }

        private static void WriteStep(SqlSession db, int jobId, string step, string message, int? affected)
        {
            db.Exec(
                "INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time) VALUES (@id, @step, @msg, @affected, GETDATE())",
                SqlSession.P("@id", jobId), SqlSession.P("@step", Truncate(step, 100)),
                SqlSession.P("@msg", Truncate(message, 1000)), SqlSession.P("@affected", (object)affected));
        }

        private static string Truncate(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}

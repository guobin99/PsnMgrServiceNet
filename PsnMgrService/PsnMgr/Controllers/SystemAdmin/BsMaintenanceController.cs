using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Web.Http;
using Newtonsoft.Json;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 数据维护：备份、整理、清理与结算、上传下载。
    /// 高危作业（清理/结算）必须维护模式 + 已完成备份 + 确认短语，且无 CS 活跃会话。
    /// </summary>
    [RoutePrefix("api/system/maintenance")]
    public class BsMaintenanceController : ApiController
    {
        private const byte StatusPending = 0;
        private const byte StatusRunning = 1;
        private const byte StatusSuccess = 2;
        private const byte StatusFailed = 3;
        private const byte StatusCancelled = 4;

        /// <summary>结算日必须早于今天的天数（CS uFinancialSettle 的界面约束，不放松）。</summary>
        private const int SettleMinDays = 5;

        /* ---------------- 作业 ---------------- */

        /// <summary>GET api/system/maintenance/jobs</summary>
        [HttpGet]
        [Route("jobs")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult Jobs(string jobType = null, int? status = null, int page = 1, int pageSize = 20)
        {
            if (page < 1) page = 1;
            pageSize = ClampInt(pageSize <= 0 ? 20 : pageSize, 1, 100);

            using (var db = SqlAccess.Open())
            {
                var sql = @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                                   Status AS status, Progress AS progress, Message AS message, Backup_Job_ID AS backupJobId,
                                   Create_User AS createUser, Create_Time AS createTime, Start_Time AS startTime,
                                   Finish_Time AS finishTime, Trace_ID AS traceId
                              FROM dbo.BS_MaintJob WHERE 1 = 1";
                var parameters = new List<System.Data.SqlClient.SqlParameter>();
                if (!string.IsNullOrWhiteSpace(jobType))
                {
                    sql += " AND Job_Type = @t";
                    parameters.Add(SqlSession.P("@t", jobType.Trim()));
                }
                if (status.HasValue)
                {
                    sql += " AND Status = @s";
                    parameters.Add(SqlSession.P("@s", (byte)status.Value));
                }
                sql += " ORDER BY Job_ID DESC";

                var all = db.Query<MaintJobDto>(sql, parameters.ToArray());
                return BsApi.Ok(new { total = all.Count, items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList() });
            }
        }

        /// <summary>GET api/system/maintenance/jobs/{id}：作业详情与步骤日志。</summary>
        [HttpGet]
        [Route("jobs/{id:int}")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult JobDetail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var job = db.QuerySingle<MaintJobDto>(
                    @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                             Status AS status, Progress AS progress, Message AS message, Backup_Job_ID AS backupJobId,
                             Create_User AS createUser, Create_Time AS createTime, Start_Time AS startTime,
                             Finish_Time AS finishTime, Trace_ID AS traceId
                        FROM dbo.BS_MaintJob WHERE Job_ID = @id", SqlSession.P("@id", id));
                if (job == null) return BsApi.NotFound("作业不存在");

                var steps = db.Query<MaintStepDto>(
                    @"SELECT ID_KEY AS idKey, Job_ID AS jobId, Step AS step, Message AS message, Affected AS affected, Log_Time AS logTime
                        FROM dbo.BS_MaintLog WHERE Job_ID = @id ORDER BY ID_KEY", SqlSession.P("@id", id));
                return BsApi.Ok(new { job, steps });
            }
        }

        /* ---------------- 维护模式 ---------------- */

        /// <summary>GET api/system/maintenance/mode</summary>
        [HttpGet]
        [Route("mode")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult GetMode()
        {
            using (var db = SqlAccess.Open())
            {
                var enabled = SysConfigStore.IsMaintenanceMode(db);
                var until = SysConfigStore.Get(db, SysConfigStore.MaintenanceUntilKey);
                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
                var activeSessions = ActiveSessions(db);
                return BsApi.Ok(new { enabled, until, runningJobs = running, activeSessions, sessionBlocked = activeSessions > 0 });
            }
        }

        /// <summary>PUT api/system/maintenance/mode：开启需无运行中作业且无 CS 活跃会话，默认两小时自动关闭。</summary>
        [HttpPut]
        [Route("mode")]
        [BsRequire("system:maintain:execute")]
        public IHttpActionResult SetMode([FromBody] MaintModeRequest request)
        {
            using (var db = SqlAccess.Open())
            {
                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");

                if (request != null && request.Enabled == true)
                {
                    if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40905", "存在运行中的维护作业（" + running + " 个），请先等待完成");
                    if (ActiveSessions(db) > 0)
                        return BsApi.StateConflict("CS 端仍有 24 小时内的活跃会话，请先让相关人员退出后再开启维护模式");
                    var hours = ClampInt(request.Hours.HasValue && request.Hours.Value > 0 ? request.Hours.Value : 2, 1, 12);
                    var until = DateTime.Now.AddHours(hours);
                    SysConfigStore.Set(db, SysConfigStore.MaintenanceModeKey, "1");
                    SysConfigStore.Set(db, SysConfigStore.MaintenanceUntilKey, until.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    ConfigAudit.Write("system", "maintenanceOn", "mode", null, new { enabled = false }, new { enabled = true, until });
                    return BsApi.Ok(new { enabled = true, until = until.ToString("yyyy-MM-dd HH:mm:ss") }, "维护模式已开启，将自动关闭");
                }

                if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40905", "存在运行中的维护作业，暂不能关闭维护模式");
                SysConfigStore.Set(db, SysConfigStore.MaintenanceModeKey, "0", "维护模式：0 关闭、1 开启");
                SysConfigStore.Set(db, SysConfigStore.MaintenanceUntilKey, string.Empty);
                ConfigAudit.Write("system", "maintenanceOff", "mode", null, new { enabled = true }, new { enabled = false });
                return BsApi.Ok(new { enabled = false }, "维护模式已关闭");
            }
        }

        /* ---------------- 备份 ---------------- */

        /// <summary>POST api/system/maintenance/backups：创建并立即执行完整备份。</summary>
        [HttpPost]
        [Route("backups")]
        [BsRequire("system:maintain:backup", "card:backup:exec")]
        public IHttpActionResult CreateBackup([FromBody] BackupRequest request)
        {
            using (var db = SqlAccess.Open())
            {
                var database = (db.Scalar("SELECT DB_NAME()") ?? string.Empty).ToString();
                var whitelist = (SysConfigStore.Get(db, "Backup.Path.Whitelist") ?? string.Empty)
                    .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();

                var kind = (request == null || string.IsNullOrWhiteSpace(request.BackupType) ? "full" : request.BackupType).Trim().ToLowerInvariant();
                if (kind != "full" && kind != "diff") return BsApi.BadRequest("备份类型只支持 full 或 diff");

                var path = (request == null ? string.Empty : request.TargetPath ?? string.Empty).Trim().Replace('/', '\\');
                var defaultName = database + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + kind.ToUpperInvariant() + ".bak";
                if (path.Length == 0)
                {
                    var root = whitelist.Count > 0 ? whitelist[0] : Path.GetTempPath();
                    path = Path.Combine(root, defaultName);
                }
                else
                {
                    // 填入目录（已存在、以分隔符结尾或末段无扩展名）时补默认文件名，
                    // 保证 BACKUP TO DISK 收到的始终是完整文件路径，避免把目录当文件导致 Msg 3201。
                    var leaf = Path.GetFileName(path.TrimEnd('\\'));
                    var looksLikeDir = Directory.Exists(path)
                                       || path.EndsWith("\\", StringComparison.Ordinal)
                                       || !leaf.Contains(".");
                    if (looksLikeDir) path = Path.Combine(path, defaultName);
                    var directory = Path.GetDirectoryName(path) ?? string.Empty;
                    if (!Directory.Exists(directory))
                    {
                        return BsApi.BadRequest("备份目录不存在：" + directory);
                    }
                }

                var dbPath = path.Replace('/', '\\');
                if (!whitelist.Any(prefix => dbPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    return BsApi.BadRequest("备份路径不在白名单内，请先在系统参数中配置 Backup.Path.Whitelist");

                var compress = request == null || request.Compression == null ? true : request.Compression.Value;
                var jobId = CreateJob(db, "backup", Path.GetFileName(path), new { path, kind, compress });
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 5 WHERE Job_ID = @id", SqlSession.P("@id", jobId));

                var name = database + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + kind.ToUpperInvariant();
                var options = compress ? "COMPRESSION, " : string.Empty;
                if (request != null && request.Verify == true) options += "CHECKSUM, ";
                var sql = kind == "diff"
                    ? "BACKUP DATABASE [" + database + "] TO DISK = @path WITH DIFFERENTIAL, " + options + "STATS = 25, NAME = @name"
                    : "BACKUP DATABASE [" + database + "] TO DISK = @path WITH " + options + "STATS = 25, NAME = @name";

                try
                {
                    db.Exec(sql, SqlSession.P("@path", dbPath), SqlSession.P("@name", name));
                    var size = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
                    db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                        SqlSession.P("@m", "备份成功，" + (size / 1024 / 1024) + " MB"), SqlSession.P("@id", jobId));
                    WriteStep(db, jobId, "BACKUP", "文件：" + dbPath + "，大小 " + (size / 1024 / 1024) + " MB", null);
                    ConfigAudit.Write("maintain", "backup", "database", database, null, new { jobId, path = dbPath, kind });
                    return BsApi.Ok(new { jobId, path = dbPath, sizeBytes = size, backupType = kind }, "备份已完成");
                }
                catch (Exception ex)
                {
                    db.Exec("UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                        SqlSession.P("@m", Truncate(ex.Message, 1000)), SqlSession.P("@id", jobId));
                    WriteStep(db, jobId, "BACKUP", ex.Message, null);
                    ConfigAudit.Write("maintain", "backup", "database", database, null,
                        new { jobId, path = dbPath, error = ex.Message }, false, ex.Message);
                    return BsApi.Fail(HttpStatusCode.InternalServerError, "50002", "备份失败：" + ex.Message);
                }
            }
        }

        /// <summary>GET api/system/maintenance/backups：备份历史（备份类作业）。</summary>
        [HttpGet]
        [Route("backups")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult Backups(int page = 1, int pageSize = 20)
        {
            if (page < 1) page = 1;
            pageSize = ClampInt(pageSize <= 0 ? 20 : pageSize, 1, 100);
            using (var db = SqlAccess.Open())
            {
                var all = db.Query<MaintJobDto>(
                    @"SELECT Job_ID AS jobId, Job_Type AS jobType, Job_Name AS jobName, Params_Json AS paramsJson,
                             Status AS status, Progress AS progress, Message AS message, Create_User AS createUser,
                             Create_Time AS createTime, Start_Time AS startTime, Finish_Time AS finishTime
                        FROM dbo.BS_MaintJob WHERE Job_Type = 'backup' ORDER BY Job_ID DESC");
                return BsApi.Ok(new { total = all.Count, items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList() });
            }
        }

        /* ---------------- 整理 ---------------- */

        /// <summary>GET api/system/maintenance/fragmentation：全部索引碎片率；tableName 支持模糊匹配（含 schema 前缀）。</summary>
        [HttpGet]
        [Route("fragmentation")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult Fragmentation(string tableName = null)
        {
            using (var db = SqlAccess.Open())
            {
                // 不再用 TOP 500 / 碎片阈值裁剪：否则小碎片表、低页数表以及筛选结果都会消失。
                // 返回当前库全部用户索引（heap 无索引，不参与重建），由前端按需筛选/排序。
                var sql = @"SELECT s.name AS schemaName, t.name AS tableName, i.name AS indexName,
                                   CAST(ps.avg_fragmentation_in_percent AS FLOAT) AS avgFragmentation, ps.page_count AS pageCount
                              FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'SAMPLED') ps
                              JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
                              JOIN sys.tables t ON t.object_id = ps.object_id
                              JOIN sys.schemas s ON s.schema_id = t.schema_id
                             WHERE i.index_id > 0";
                var parameters = new List<System.Data.SqlClient.SqlParameter>();
                if (!string.IsNullOrWhiteSpace(tableName))
                {
                    // 模糊匹配并转义 LIKE 通配符，保证 ST_Person 之类的下划线按字面匹配。
                    var like = "%" + tableName.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
                    sql += " AND (t.name LIKE @t ESCAPE '!' OR s.name + '.' + t.name LIKE @t ESCAPE '!')";
                    parameters.Add(SqlSession.P("@t", like));
                }
                sql += " ORDER BY ps.avg_fragmentation_in_percent DESC, t.name, i.name";
                return BsApi.Ok(db.Query<FragmentationDto>(sql, parameters.ToArray()));
            }
        }

        /// <summary>POST api/system/maintenance/rebuild：重建指定索引。</summary>
        [HttpPost]
        [Route("rebuild")]
        [BsRequire("system:maintain:rebuild")]
        public IHttpActionResult Rebuild([FromBody] MaintObjectRequest request)
        {
            var targets = request == null || request.Items == null ? new List<MaintObject>() : request.Items;
            if (targets.Count == 0) return BsApi.BadRequest("请选择要重建的索引");

            using (var db = SqlAccess.Open())
            {
                var jobId = CreateJob(db, "rebuild", "索引重建 " + targets.Count + " 项", new { items = targets });
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE() WHERE Job_ID = @id", SqlSession.P("@id", jobId));

                var succeeded = 0;
                var failed = 0;
                var messages = new List<string>();
                var index = 0;
                foreach (var item in targets)
                {
                    index++;
                    var table = Sanitize(item.TableName);
                    var indexName = Sanitize(item.IndexName);
                    if (table.Length == 0 || indexName.Length == 0) { failed++; continue; }
                    try
                    {
                        var started = DateTime.Now;
                        db.Exec("ALTER INDEX [" + indexName + "] ON [dbo].[" + table + "] REBUILD");
                        var elapsed = (int)(DateTime.Now - started).TotalMilliseconds;
                        WriteStep(db, jobId, "REBUILD " + table + "." + indexName, "耗时 " + elapsed + " ms", null);
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        messages.Add(table + "." + indexName + "：" + ex.Message);
                        WriteStep(db, jobId, "REBUILD " + table + "." + indexName, ex.Message, null);
                    }
                    db.Exec("UPDATE dbo.BS_MaintJob SET Progress = @p WHERE Job_ID = @id",
                        SqlSession.P("@p", (int)(index * 100.0 / targets.Count)), SqlSession.P("@id", jobId));
                }

                var status = failed == 0 ? StatusSuccess : (succeeded > 0 ? StatusSuccess : StatusFailed);
                var message = "成功 " + succeeded + " 项，失败 " + failed + " 项";
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = @s, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                    SqlSession.P("@s", status), SqlSession.P("@m", message), SqlSession.P("@id", jobId));
                ConfigAudit.Write("maintain", "rebuild", "index", null, null, new { jobId, succeeded, failed });
                return BsApi.Ok(new { jobId, succeeded, failed, messages }, message);
            }
        }

        /// <summary>POST api/system/maintenance/stats：更新统计信息。</summary>
        [HttpPost]
        [Route("stats")]
        [BsRequire("system:maintain:rebuild")]
        public IHttpActionResult UpdateStats([FromBody] MaintObjectRequest request)
        {
            var tables = (request == null || request.Tables == null ? new List<string>() : request.Tables)
                .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
            if (tables.Count == 0) return BsApi.BadRequest("请选择要更新统计信息的表");

            using (var db = SqlAccess.Open())
            {
                var jobId = CreateJob(db, "stats", "更新统计信息 " + tables.Count + " 张表", new { tables });
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE() WHERE Job_ID = @id", SqlSession.P("@id", jobId));

                var succeeded = 0;
                var failed = 0;
                foreach (var table in tables)
                {
                    var name = Sanitize(table);
                    if (name.Length == 0) { failed++; continue; }
                    try
                    {
                        db.Exec("UPDATE STATISTICS [dbo].[" + name + "]");
                        WriteStep(db, jobId, "STATS " + name, "已更新", null);
                        succeeded++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        WriteStep(db, jobId, "STATS " + name, ex.Message, null);
                    }
                }

                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                    SqlSession.P("@m", "成功 " + succeeded + " 张，失败 " + failed + " 张"), SqlSession.P("@id", jobId));
                ConfigAudit.Write("maintain", "stats", "table", null, null, new { jobId, succeeded, failed });
                return BsApi.Ok(new { jobId, succeeded, failed }, "成功 " + succeeded + " 张，失败 " + failed + " 张");
            }
        }

        /* ---------------- 清理与结算 ---------------- */

        /// <summary>GET api/system/maintenance/cleanup/preview：只统计不写库。</summary>
        [HttpGet]
        [Route("cleanup/preview")]
        [BsRequire("system:maintain:view", "card:backup:view", "card:clean:view", "card:settlement:view")]
        public IHttpActionResult CleanupPreview(string cutoffDate = null)
        {
            DateTime cutoff;
            if (!DateTime.TryParse(cutoffDate, out cutoff))
                return BsApi.BadRequest("请指定截止日期（yyyy-MM-dd）");

            using (var db = SqlAccess.Open())
            {
                var tables = LoadClearTables(db);
                var rows = new List<object>();
                var totalRows = 0;
                foreach (var table in tables)
                {
                    var tableName = Sanitize(table.tableName);
                    var dateField = Sanitize(table.dateField);
                    if (tableName.Length == 0 || dateField.Length == 0) continue;
                    var exists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t,'U') IS NULL THEN 0 ELSE 1 END",
                        SqlSession.P("@t", "dbo." + tableName)) == 1;
                    var count = exists
                        ? db.ScalarInt("SELECT COUNT(1) FROM [dbo].[" + tableName + "] WHERE [" + dateField + "] < @cutoff",
                            SqlSession.P("@cutoff", cutoff))
                        : 0;
                    totalRows += count;
                    rows.Add(new
                    {
                        tableName,
                        dateField,
                        rows = count,
                        historyTable = tableName + "History",
                        historyExists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t,'U') IS NULL THEN 0 ELSE 1 END",
                            SqlSession.P("@t", "dbo." + tableName + "History")) == 1
                    });
                }

                var affectedPersons = db.ScalarInt(
                    "SELECT COUNT(DISTINCT Person_ID) FROM dbo.XF_Consume WHERE Consume_Time < @cutoff", SqlSession.P("@cutoff", cutoff));

                return BsApi.Ok(new
                {
                    cutoffDate = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    tables = rows,
                    totalRows,
                    affectedPersons,
                    activeSessions = ActiveSessions(db),
                    maintenanceMode = SysConfigStore.IsMaintenanceMode(db),
                    confirmPhrase = "确认清理至 " + cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                });
            }
        }

        /// <summary>POST api/system/maintenance/cleanup：事务内按 Delete_Index 顺序结转并删除。</summary>
        [HttpPost]
        [Route("cleanup")]
        [BsRequire("system:maintain:cleanup", "card:clean:exec")]
        public IHttpActionResult Cleanup([FromBody] CleanupRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            DateTime cutoff;
            if (!DateTime.TryParse(request.CutoffDate, out cutoff))
                return BsApi.BadRequest("请指定截止日期（yyyy-MM-dd）");
            var phrase = "确认清理至 " + cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!string.Equals((request.ConfirmPhrase ?? string.Empty).Trim(), phrase, StringComparison.Ordinal))
                return BsApi.BadRequest("确认短语不正确，应输入：" + phrase);
            if (request.BackupDone != true) return BsApi.BadRequest("执行清理前必须完成数据库备份");
            if (request.CsExited != true) return BsApi.BadRequest("请确认 CS 端已全部退出");

            using (var db = SqlAccess.Open())
            {
                if (!SysConfigStore.IsMaintenanceMode(db)) return BsApi.Fail(HttpStatusCode.Conflict, "40904", "请先开启维护模式");

                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
                if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40905", "存在运行中的维护作业");
                if (ActiveSessions(db) > 0) return BsApi.StateConflict("CS 端仍有 24 小时内的活跃会话，请先退出");

                var tables = LoadClearTables(db);
                var jobId = CreateJob(db, "cleanup", "数据清理至 " + cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    new { cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), phrase });
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE() WHERE Job_ID = @id", SqlSession.P("@id", jobId));

                var details = new List<object>();
                db.Begin();
                try
                {
                    var index = 0;
                    foreach (var table in tables)
                    {
                        index++;
                        var tableName = Sanitize(table.tableName);
                        var dateField = Sanitize(table.dateField);
                        var history = tableName + "History";
                        if (tableName.Length == 0 || dateField.Length == 0) continue;

                        var exists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t,'U') IS NULL THEN 0 ELSE 1 END",
                            SqlSession.P("@t", "dbo." + tableName)) == 1;
                        if (!exists) continue;
                        var historyExists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@t,'U') IS NULL THEN 0 ELSE 1 END",
                            SqlSession.P("@t", "dbo." + history)) == 1;
                        if (!historyExists)
                            throw new InvalidOperationException("缺少历史表 " + history + "，已整体回滚");

                        var copied = db.Exec(
                            "INSERT INTO [dbo].[" + history + "] SELECT * FROM [dbo].[" + tableName + "] WHERE [" + dateField + "] < @cutoff",
                            SqlSession.P("@cutoff", cutoff));
                        var deleted = db.Exec(
                            "DELETE FROM [dbo].[" + tableName + "] WHERE [" + dateField + "] < @cutoff",
                            SqlSession.P("@cutoff", cutoff));
                        WriteStep(db, jobId, tableName, "结转 " + copied + " 行、删除 " + deleted + " 行", deleted);
                        details.Add(new { tableName, copied, deleted });
                        db.Exec("UPDATE dbo.BS_MaintJob SET Progress = @p WHERE Job_ID = @id",
                            SqlSession.P("@p", (int)(index * 100.0 / Math.Max(1, tables.Count))), SqlSession.P("@id", jobId));
                    }
                    db.Exec("UPDATE dbo.BS_MaintJob SET Status = 2, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                        SqlSession.P("@m", "清理完成，共 " + details.Count + " 张表"), SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    db.Exec("UPDATE dbo.BS_MaintJob SET Status = 3, Progress = 100, Finish_Time = GETDATE(), Message = @m WHERE Job_ID = @id",
                        SqlSession.P("@m", Truncate(ex.Message, 1000)), SqlSession.P("@id", jobId));
                    WriteStep(db, jobId, "ROLLBACK", ex.Message, null);
                    ConfigAudit.Write("maintain", "cleanup", "database", null, null,
                        new { jobId, error = ex.Message }, false, ex.Message);
                    return BsApi.Fail(HttpStatusCode.InternalServerError, "50002", "清理失败，已整体回滚：" + ex.Message);
                }

                ConfigAudit.Write("maintain", "cleanup", "database", null,
                    new { cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, new { jobId, tables = details });
                return BsApi.Ok(new { jobId, tables = details }, "清理已完成");
            }
        }

        /// <summary>
        /// GET api/system/maintenance/settle/preview：九段结算预演，只统计不写库。
        /// 与 NetCore 版同名同契约，字段与前端 SettlePreviewResult 一一对应。
        /// </summary>
        [HttpGet]
        [Route("settle/preview")]
        [BsRequire("system:maintain:view", "card:settlement:view")]
        public IHttpActionResult SettlePreview(string settleDate = null, string deptNos = null)
        {
            // 默认取最晚可结算日（今天 - 5 天），与 CS uFinancialSettle 的界面约束一致
            var date = DateTime.Today.AddDays(-SettleMinDays);
            if (!string.IsNullOrWhiteSpace(settleDate))
            {
                DateTime parsed;
                if (!DateTime.TryParse(settleDate, out parsed))
                    return BsApi.BadRequest("结算日格式不正确（yyyy-MM-dd）");
                date = parsed.Date;
            }

            using (var db = SqlAccess.Open())
            {
                decimal balanceGap;
                int missingAccounts;
                var segments = BsCardSettleEngine.Preview(db, date, out balanceGap, out missingAccounts);

                var totalAmount = 0m;
                var totalPersons = 0;
                foreach (var segment in segments)
                {
                    totalAmount += segment.amount;
                    if (segment.persons > totalPersons) totalPersons = segment.persons;
                }

                var last = LatestSettleDate(db);
                var alreadyDone = SettleAlreadyDone(db, date);
                var earliest = DateTime.Today.AddDays(-SettleMinDays);
                var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                return BsApi.Ok(new
                {
                    settleDate = dateText,
                    deptNos,
                    segments,
                    totalAmount,
                    totalPersons,
                    balanceGap,
                    missingAccounts,
                    lastSettleDate = last == null ? (string)null : last.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    earliestDate = earliest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    settleable = !alreadyDone && date.Date <= earliest.Date,
                    alreadyDone,
                    confirmCode = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    minDays = SettleMinDays,
                    runningJobs = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1"),
                    note = "预演不写库；执行前会复核 5 天规则、重复结算与确认码"
                });
            }
        }

        /// <summary>POST api/system/maintenance/settle：结算任务交由 CS 结算程序执行，BS 只建单与留痕。</summary>
        [HttpPost]
        [Route("settle")]
        [BsRequire("system:maintain:execute", "card:settlement:exec")]
        public IHttpActionResult Settle([FromBody] CleanupRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            DateTime cutoff;
            if (!DateTime.TryParse(request.CutoffDate, out cutoff))
                return BsApi.BadRequest("请指定结算截止日期");

            using (var db = SqlAccess.Open())
            {
                if (!SysConfigStore.IsMaintenanceMode(db)) return BsApi.Fail(HttpStatusCode.Conflict, "40904", "请先开启维护模式");
                if (request.BackupDone != true) return BsApi.BadRequest("执行结算前必须完成数据库备份");

                // 门禁与 NetCore 版一致：作业互斥 40913 → 5 天规则 40918 → 重复结算 40919 → 确认码 40920
                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1");
                if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40913", "有作业正在执行，请等待完成后再结算");
                if (cutoff.Date > DateTime.Today.AddDays(-SettleMinDays))
                    return BsApi.Fail(HttpStatusCode.Conflict, "40918",
                        "结算日必须早于今天 " + SettleMinDays + " 天以上（CS 界面约束）");
                if (SettleAlreadyDone(db, cutoff))
                    return BsApi.Fail(HttpStatusCode.Conflict, "40919",
                        "该结算日已完成结算或与上次结算日重复，请选择更晚的日期");

                var expectCode = cutoff.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (!string.Equals((request.ConfirmCode ?? string.Empty).Trim(), expectCode, StringComparison.Ordinal))
                    return BsApi.Fail(HttpStatusCode.Conflict, "40920", "确认码不正确，请输入 " + expectCode);

                var jobId = CreateJob(db, "settle", "财务结算至 " + cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    new { cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), note = "结算计算口径复用 CS uFinancialSettle" });
                db.Exec(@"UPDATE dbo.BS_MaintJob SET Status = 0, Finish_Time = GETDATE(),
                                 Message = N'已创建结算任务，请在 CS 结算程序执行，执行完成后回填结果'
                           WHERE Job_ID = @id", SqlSession.P("@id", jobId));
                WriteStep(db, jobId, "CREATE", "结算任务已创建，等待 CS 结算程序执行", null);
                ConfigAudit.Write("maintain", "settle", "database", null, null,
                    new { jobId, cutoff = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
                return BsApi.Ok(new { jobId, status = 0 }, "结算任务已创建，请在 CS 结算程序执行");
            }
        }

        /* ---------------- 上传下载 ---------------- */

        /// <summary>POST api/system/maintenance/transfer：创建上传/下载任务（由调度器或 5501 服务执行）。</summary>
        [HttpPost]
        [Route("transfer")]
        [BsRequire("system:maintain:execute")]
        public IHttpActionResult Transfer([FromBody] TransferRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var direction = (string.IsNullOrWhiteSpace(request.Direction) ? "down" : request.Direction).Trim().ToLowerInvariant();
            if (direction != "up" && direction != "down") return BsApi.BadRequest("方向只支持 up 或 down");
            var taskCode = (request.TaskCode ?? string.Empty).Trim();
            if (taskCode.Length == 0) return BsApi.BadRequest("请选择同步任务");

            using (var db = SqlAccess.Open())
            {
                var task = db.QuerySingle<SyncTaskDto>(
                    "SELECT Task_ID AS taskId, Task_Code AS taskCode, Task_Type AS taskType FROM dbo.BS_SyncTask WHERE Task_Code = @c",
                    SqlSession.P("@c", taskCode));
                if (task == null) return BsApi.NotFound("同步任务不存在");

                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SyncLog WHERE Task_Code = @c AND Status = 0", SqlSession.P("@c", taskCode));
                if (running > 0) return BsApi.Fail(HttpStatusCode.Conflict, "40905", "该任务正在执行中，请稍后再试");

                // 先入队拿到同步记录号，再建作业并把 syncLogId 写进参数，执行器据此回写作业进度
                var syncId = Convert.ToInt64(db.Scalar(
                    @"INSERT INTO dbo.BS_SyncLog (Task_Code, Sync_Type, Direction, Target, Target_Key, Status, Message, Trace_ID, Create_Time)
                      OUTPUT INSERTED.ID_KEY
                      VALUES (@code, @type, @dir, @target, @key, 0, N'已提交，等待执行', @trace, GETDATE())",
                    SqlSession.P("@code", taskCode), SqlSession.P("@type", task.taskType), SqlSession.P("@dir", direction),
                    SqlSession.P("@target", request.Target), SqlSession.P("@key", request.TargetKey),
                    SqlSession.P("@trace", Guid.NewGuid().ToString("N"))));

                var jobId = CreateJob(db, "transfer", taskCode + (direction == "up" ? " 上传" : " 下载"),
                    new { taskCode, direction, target = request.TargetKey, syncLogId = syncId });
                db.Exec("UPDATE dbo.BS_MaintJob SET Status = 0, Message = N'任务已提交' WHERE Job_ID = @id", SqlSession.P("@id", jobId));

                ConfigAudit.Write("maintain", "transfer", "syncTask", taskCode, null, new { jobId, direction });
                return BsApi.Ok(new { jobId, direction, taskCode }, "任务已提交");
            }
        }

        /* ---------------- 内部 ---------------- */

        public sealed class ClearTableRow
        {
            public string tableName { get; set; }
            public string dateField { get; set; }
            public int deleteIndex { get; set; }

            public ClearTableRow()
            {
                tableName = string.Empty;
                dateField = string.Empty;
            }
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

        /// <summary>CS 参数 ST_SysParam(SETTLEDATE) 里记录的结算日，取不到返回 null。</summary>
        private static DateTime? LatestSettleDate(SqlSession db)
        {
            var value = db.Scalar(
                "SELECT TOP 1 Param_Value FROM dbo.ST_SysParam WHERE UPPER(Param_Code) = 'SETTLEDATE'");
            var text = value == null || value is DBNull ? string.Empty : Convert.ToString(value);
            if (string.IsNullOrWhiteSpace(text)) return null;
            DateTime parsed;
            return DateTime.TryParse(text, out parsed) ? (DateTime?)parsed.Date : null;
        }

        /// <summary>该结算日是否已结算过：BS 作业留痕或 CS 结算参数任一命中即视为重复。</summary>
        private static bool SettleAlreadyDone(SqlSession db, DateTime settleDate)
        {
            var text = settleDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var done = db.ScalarInt(
                @"SELECT COUNT(1) FROM dbo.BS_MaintJob
                   WHERE Job_Type = 'settle' AND Status = 2 AND Params_Json LIKE @like",
                SqlSession.P("@like", "%" + text + "%"));
            if (done > 0) return true;
            var last = LatestSettleDate(db);
            return last != null && last.Value.Date == settleDate.Date;
        }

        private static List<ClearTableRow> LoadClearTables(SqlSession db)
        {
            return db.Query<ClearTableRow>(
                @"SELECT Table_Name AS tableName, Date_Field AS dateField, ISNULL(Delete_Index, 0) AS deleteIndex
                    FROM dbo.ST_ClearTable ORDER BY ISNULL(Delete_Index, 0)");
        }

        private static int ActiveSessions(SqlSession db)
        {
            return db.ScalarInt(
                "SELECT COUNT(1) FROM dbo.ST_UserInfo WHERE Is_Using = 1 AND Login_Time > DATEADD(hour, -24, GETDATE())");
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            return new string(name.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static string Truncate(string value, int max)
        {
            if (value == null) return string.Empty;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}

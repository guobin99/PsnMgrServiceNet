using Newtonsoft.Json;
using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Http;

namespace PsnMgr.Controllers.Consume
{
    /// <summary>
    /// 端机状态（文档第十四章，CS 的 TfrmMocState / SF_0501）。
    /// 只读 ST_MOC 与 XF_CollectLog，不建业务表：在线判定只用 ST_MOC.Comm_Status，
    /// BS 自己算的 Online_Status 仅作派生展示；“正在下载”改为读 BS_MaintJobItem 的作业态，
    /// 不再依赖 Comm_Content 的文案匹配（文案只用于展示）。
    /// 四个写动作都落 BS_MaintJob（Job_Type=mocstate）与逐台明细，受理即返回，后台按台推进。
    /// </summary>
    [RoutePrefix("api/consume/terminal-state")]
    public class BsConsumeTerminalStatesController : BsConsumeControllerBase
    {
        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        private const string SelectSql = @"
    SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName, m.Area_No AS areaNo, a.Area_Name AS areaName,
           m.MOC_Type AS mocType, ISNULL(m.KQ_UseType, 0) AS useType, ISNULL(m.Consume_Mode, 1) AS consumeMode,
           m.IP_Addr AS ipAddr, m.Addr485 AS addr485, m.COM_No AS comNo,
           ISNULL(m.Comm_Status, 0) AS commStatus, m.Comm_Content AS commContent,
           m.Download_Status AS downloadStatus, m.Download_Time AS downloadTime,
           ISNULL(m.ISSel, 0) AS isSel, x.Last_State_Time AS lastStateTime,
           ISNULL(x.Is_Enabled, 1) AS enabled,
           (SELECT COUNT(1) FROM dbo.BS_MaintJobItem i
             WHERE i.MOC_No = m.MOC_No AND i.Status = 1) AS runningJobs,
           (SELECT TOP 1 i.Job_ID FROM dbo.BS_MaintJobItem i
             WHERE i.MOC_No = m.MOC_No AND i.Status = 1 ORDER BY i.Item_ID DESC) AS runningJobId,
           ld.lastStatus AS lastJobStatus, ld.lastName AS lastJobName,
           ld.lastMessage AS lastJobMessage, ld.lastTime AS lastJobTime,
           ld.lastTaskNo AS lastJobTaskNo
      FROM dbo.ST_MOC m
      LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
      LEFT JOIN dbo.BS_MocExt x ON x.MOC_No = m.MOC_No" +
      BsConsumeLastDownload.ApplySql + @"
     WHERE m.System_No = 'SF' AND ISNULL(m.MOC_Type, 'MOC') <> 'MDC'";

        /// <summary>GET api/consume/terminal-state：终端状态列表（支持 areaNo、useType、status、keyword）。</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("consume:mocstate:view")]
        public IHttpActionResult List(string areaNo = null, int? useType = null, int? status = null, string keyword = null)
        {
            var db = OpenDb();
            var where = string.Empty;
            var parameters = new List<System.Data.SqlClient.SqlParameter>();
            if (!string.IsNullOrWhiteSpace(areaNo))
            {
                where += " AND m.Area_No = @area";
                parameters.Add(SqlSession.P("@area", ConsumeRules.Trim(areaNo)));
            }
            if (useType.HasValue && useType.Value > 0)
            {
                where += " AND m.KQ_UseType = @useType";
                parameters.Add(SqlSession.P("@useType", useType.Value));
            }
            // status=0 是「脱机」这一有效筛选值，不能像 useType 那样用 >0 排除；
            // 早先写成 HasValue && Value > 0，前端选「脱机」时会被当成未筛选，返回全部终端。
            if (status.HasValue)
            {
                where += " AND ISNULL(m.Comm_Status, 0) = @st";
                parameters.Add(SqlSession.P("@st", status.Value));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where += " AND (m.MOC_No LIKE @key OR m.MOC_Name LIKE @key OR m.IP_Addr LIKE @key OR m.Addr485 LIKE @key)";
                parameters.Add(SqlSession.P("@key", "%" + ConsumeRules.Trim(keyword) + "%"));
            }

            var items = db.Query<ConsumeMocStateRow>(SelectSql + where + " ORDER BY LEN(m.MOC_No), m.MOC_No",
                parameters.ToArray());
            var modeLabels = BsConsumeModeCatalog.Load(db).ToDictionary(item => item.value, item => item.label);
            foreach (var item in items) Fill(item, modeLabels);

            var keep = ConsumeCollectLog.KeepMinutes(db);
            var logSwitch = db.Scalar("SELECT TOP 1 Config_Value FROM dbo.BS_SysConfig WHERE Config_Key = 'ISSHOWXFLOG'") as string;

            return BsApi.Ok(new
            {
                total = items.Count,
                items,
                summary = SummaryOf(db),
                useTypes = ConsumeMoc.UseTypes.Select(item => new { value = item.useType, label = item.label }),
                logSwitch = ConsumeRules.Trim(logSwitch) == "1",
                logKeepMinutes = keep,
                pollSeconds = 3,
                hint = "状态每 3 秒刷新；下发期间暂停刷新，避免误以为状态未变",
            });
        }

        /// <summary>GET api/consume/terminal-state/summary：联机/脱机台数统计。</summary>
        [HttpGet]
        [Route("summary")]
        [BsRequire("consume:mocstate:view")]
        public IHttpActionResult Summary()
        {
            var db = OpenDb();
            return BsApi.Ok(SummaryOf(db));
        }

        /// <summary>GET api/consume/terminal-state/{mocNo}：单台状态详情（含最近 20 条实时日志）。</summary>
        [HttpGet]
        [Route("{mocNo}")]
        [BsRequire("consume:mocstate:view")]
        public IHttpActionResult Detail(string mocNo = null)
        {
            var no = ConsumeRules.Trim(mocNo);
            var db = OpenDb();
            var row = db.QuerySingle<ConsumeMocStateRow>(SelectSql + " AND m.MOC_No = @no", SqlSession.P("@no", no));
            if (row == null) return BsApi.Fail((System.Net.HttpStatusCode)404, "40404", "终端不存在或不属于消费子系统");
            Fill(row, BsConsumeModeCatalog.Load(db).ToDictionary(item => item.value, item => item.label));

            var recent = db.Query<ConsumeCollectLogRow>(@"
SELECT TOP 20 Id_Key AS idKey, Log_DateTime AS logTime, Log_Msg AS message
  FROM dbo.XF_CollectLog ORDER BY Id_Key DESC");

            var jobs = db.Query<ConsumeMocJobRow>(@"
SELECT TOP 5 j.Job_ID AS jobId, j.Job_Name AS jobName, ISNULL(j.Sub_Type, 0) AS subType,
       j.Status AS status, j.Progress AS progress,
       j.Message AS message, j.Create_Time AS createTime, j.Finish_Time AS finishTime
  FROM dbo.BS_MaintJob j
 WHERE j.Job_Type = 'mocstate'
   AND EXISTS (SELECT 1 FROM dbo.BS_MaintJobItem i WHERE i.Job_ID = j.Job_ID AND i.MOC_No = @no)
 ORDER BY j.Job_ID DESC", SqlSession.P("@no", no));

            return BsApi.Ok(new
            {
                item = row,
                recentLogs = recent,
                jobs,
                incrementPrompt = ConsumeMoc.AskIncrement(row.useType),
                serviceAddress = DescribeAddress(db),
            });
        }

        /// <summary>POST api/consume/terminal-state/push-param：下传参数（逐台执行，汇总成败）。</summary>
        [HttpPost]
        [Route("push-param")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult PushParam([FromBody] ConsumeMocListRequest request)
        {
            return Accept(request, "PushParam", "下传终端参数", MocJob.SubPushParam, false);
        }

        /// <summary>POST api/consume/terminal-state/push-list：下传名单，increment 决定全量还是增量。</summary>
        [HttpPost]
        [Route("push-list")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult PushList([FromBody] ConsumeMocListRequest request)
        {
            var increment = request != null && request.Increment == true;
            return Accept(request, "PushList", increment ? "增量下传名单" : "全量下传名单", MocJob.SubPushList, increment);
        }

        /// <summary>POST api/consume/terminal-state/collect-offline：收集脱机记录。</summary>
        [HttpPost]
        [Route("collect-offline")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult CollectOffline([FromBody] ConsumeMocListRequest request)
        {
            return Accept(request, "CollectOffline", "收集脱机记录", MocJob.SubCollectOffline, false);
        }

        /// <summary>
        /// POST api/consume/terminal-state/upload-cache：提交消费缓存。
        /// 四个存储过程同事务执行，属于全局动作，执行期间不接受其它下传动作。
        /// </summary>
        [HttpPost]
        [Route("upload-cache")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult UploadCache()
        {
            var db = OpenDb();

            var busy = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Status = 1");
            if (busy > 0) return BsApi.Fail((System.Net.HttpStatusCode)409, "40406", "有终端正在执行下发动作，请等待完成后再提交缓存");

            var jobId = MocJob.Create(db, "UploadCache", "提交消费缓存", MocJob.SubUploadCache, new string[0], null, CurrentUser);
            db.Exec("UPDATE dbo.BS_MaintJob SET Status = 1, Start_Time = GETDATE(), Progress = 10 WHERE Job_ID = @id",
                SqlSession.P("@id", jobId));

            var result = ConsumeCacheUpload.Run(db);
            db.Exec(@"UPDATE dbo.BS_MaintJob SET Status = @st, Progress = 100, Finish_Time = GETDATE(), Message = @msg WHERE Job_ID = @id",
                SqlSession.P("@st", result.ok ? 2 : 3),
                SqlSession.P("@msg", ConsumeRules.Cut(result.message, 1000)),
                SqlSession.P("@id", jobId));
            db.Exec("INSERT INTO dbo.BS_MaintLog (Job_ID, Step, Message, Affected, Log_Time) VALUES (@id, @step, @msg, @n, GETDATE())",
                SqlSession.P("@id", jobId),
                SqlSession.P("@step", result.ok ? "UPLOAD_CACHE" : "FAILED"),
                SqlSession.P("@msg", ConsumeRules.Cut(result.message, 1000)),
                SqlSession.P("@n", Math.Max(result.affected[0], 0)));

            BsAudit.Log("consume-mocstate", "upload-cache", "maintjob", jobId.ToString(CultureInfo.InvariantCulture),
                null, new { ok = result.ok, message = result.message });

            if (!result.ok) return BsApi.ServerError(result.message);
            return BsApi.Ok(new { jobId, message = result.message });
        }

        /// <summary>GET api/consume/terminal-state/jobs/{jobId}：动作作业进度与逐台结果。</summary>
        [HttpGet]
        [Route("jobs/{jobId:int}")]
        [BsRequire("consume:mocstate:view")]
        public IHttpActionResult Job(int jobId)
        {
            var db = OpenDb();
            var job = db.QuerySingle<ConsumeMocJobRow>(@"
SELECT Job_ID AS jobId, Job_Name AS jobName, ISNULL(Sub_Type, 0) AS subType,
       Status AS status, Progress AS progress, Message AS message,
       Create_User AS createUser, Create_Time AS createTime, Start_Time AS startTime, Finish_Time AS finishTime
  FROM dbo.BS_MaintJob WHERE Job_ID = @id AND Job_Type = 'mocstate'", SqlSession.P("@id", jobId));
            if (job == null) return BsApi.Fail((System.Net.HttpStatusCode)404, "40404", "作业不存在");

            var items = db.Query<ConsumeMocJobItemView>(@"
SELECT i.Item_ID AS itemId, i.MOC_No AS mocNo, m.MOC_Name AS mocName, i.Status AS status,
       i.Message AS message, i.Retry_Count AS retryCount, i.Start_Time AS startTime, i.Finish_Time AS finishTime
  FROM dbo.BS_MaintJobItem i
  LEFT JOIN dbo.ST_MOC m ON m.MOC_No = i.MOC_No
 WHERE i.Job_ID = @id
 ORDER BY i.Item_ID", SqlSession.P("@id", jobId));

            foreach (var item in items) item.statusText = ItemStatusText(item.status);
            job.statusText = JobStatusText(job.status);
            job.subTypeText = SubTypeText(job.subType);

            var success = items.Count(i => i.status == 2);
            var fail = items.Count(i => i.status == 3);
            var running = items.Count(i => i.status == 0 || i.status == 1);

            return BsApi.Ok(new
            {
                job,
                items,
                successCount = success,
                failCount = fail,
                runningCount = running,
                canRetry = fail > 0 && running == 0,
                summary = fail == 0 && running == 0
                    ? string.Format(CultureInfo.InvariantCulture, "{0} 台成功", success)
                    : string.Format(CultureInfo.InvariantCulture, "{0} 台成功、{1} 台失败", success, fail)
                      + (running > 0 ? string.Format(CultureInfo.InvariantCulture, "，{0} 台排队或执行中", running) : string.Empty),
            });
        }

        /// <summary>POST api/consume/terminal-state/jobs/{jobId}/retry：失败终端重试。</summary>
        [HttpPost]
        [Route("jobs/{jobId:int}/retry")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult RetryJob(int jobId)
        {
            var db = OpenDb();
            var job = db.QuerySingle<ConsumeMocJobRow>(
                "SELECT Job_ID AS jobId, Job_Name AS jobName, ISNULL(Sub_Type, 0) AS subType, Status AS status, Params_Json AS paramsJson FROM dbo.BS_MaintJob WHERE Job_ID = @id AND Job_Type = 'mocstate'",
                SqlSession.P("@id", jobId));
            if (job == null) return BsApi.Fail((System.Net.HttpStatusCode)404, "40404", "作业不存在");

            var failed = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Job_ID = @id AND Status = 3",
                SqlSession.P("@id", jobId));
            if (failed == 0) return BsApi.Fail((System.Net.HttpStatusCode)409, "40406", "该作业没有失败终端，无需重试");

            var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Job_ID = @id AND Status IN (0, 1)",
                SqlSession.P("@id", jobId));
            if (running > 0) return BsApi.Fail((System.Net.HttpStatusCode)409, "40406", "该作业仍在执行，请等待完成后再重试");

            db.Exec(@"UPDATE dbo.BS_MaintJobItem SET Status = 0, Message = N'等待重试', Start_Time = NULL, Finish_Time = NULL
 WHERE Job_ID = @id AND Status = 3", SqlSession.P("@id", jobId));
            db.Exec(@"UPDATE dbo.BS_MaintJob SET Status = 0, Progress = 0, Message = N'重试中', Finish_Time = NULL WHERE Job_ID = @id",
                SqlSession.P("@id", jobId));

            // 子类型是权威来源（老数据没有 Sub_Type 时才退回按作业名猜）
            var action = job.subType > 0 ? ActionOfSubType(job.subType) : ParseAction(job.jobName);
            var increment = (job.jobName ?? string.Empty).IndexOf("增量", StringComparison.Ordinal) >= 0;
            MocJob.Start(jobId, action, increment, "MocState");

            BsAudit.Log("consume-mocstate", "retry", "maintjob", jobId.ToString(CultureInfo.InvariantCulture),
                null, new { failed });

            return BsApi.Ok(new { jobId, affected = failed, message = string.Format(CultureInfo.InvariantCulture, "{0} 台终端已重新排队", failed) });
        }

        /// <summary>GET api/consume/terminal-state/logs：实时消费日志（游标增量，afterId=0 返回最近 50 行）。</summary>
        [HttpGet]
        [Route("logs")]
        [BsRequire("consume:mocstate:view")]
        public IHttpActionResult Logs(int afterId = 0, int limit = 50)
        {
            limit = limit <= 0 ? 50 : Math.Min(limit, 200);
            var db = OpenDb();

            var items = afterId <= 0
                ? db.Query<ConsumeCollectLogRow>(
                    "SELECT TOP (@n) Id_Key AS idKey, Log_DateTime AS logTime, Log_Msg AS message FROM dbo.XF_CollectLog ORDER BY Id_Key DESC",
                    SqlSession.P("@n", limit))
                : ConsumeCollectLog.Read(db, afterId, limit);

            if (afterId <= 0) items = items.OrderBy(item => item.idKey).ToList();

            var nextId = items.Count > 0 ? items[items.Count - 1].idKey : afterId;
            var keep = ConsumeCollectLog.KeepMinutes(db);

            return BsApi.Ok(new
            {
                items,
                nextId,
                serverTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                keepMinutes = keep,
                pollSeconds = 2,
            });
        }

        /// <summary>PUT api/consume/terminal-state/logs/switch：开启/关闭实时日志（状态记 ISSHOWXFLOG）。</summary>
        [HttpPut]
        [Route("logs/switch")]
        [BsRequire("consume:mocstate:exec")]
        public IHttpActionResult SwitchLog([FromBody] ConsumeMocLogSwitchRequest request)
        {
            var enabled = request != null && request.Enabled == true;
            var db = OpenDb();
            var value = enabled ? "1" : "0";

            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SysConfig WHERE Config_Key = 'ISSHOWXFLOG'");
            if (exists == 0)
            {
                db.Exec("INSERT INTO dbo.BS_SysConfig (Config_Key, Config_Value, Remark, Update_Time) VALUES ('ISSHOWXFLOG', @v, N'端机状态-显示实时消费日志', GETDATE())",
                    SqlSession.P("@v", value));
            }
            else
            {
                db.Exec("UPDATE dbo.BS_SysConfig SET Config_Value = @v, Update_Time = GETDATE() WHERE Config_Key = 'ISSHOWXFLOG'",
                    SqlSession.P("@v", value));
            }

            // 清理过期日志只在开启时做一次，与 CS 的“保留窗口”口径一致
            var cleaned = enabled ? ConsumeCollectLog.Cleanup(db, ConsumeCollectLog.KeepMinutes(db)) : 0;

            // CS 原版 fnIsShowXFLog → fnMocControl(4)：把动作码发给所有 XF_Collect 通道。
            // 收集端（Chg_Status=0）收到动作码 4（报文 1 基，服务端减 1 后命中 case 4）才把 gIsSaveLogToDB 置 True；
            // 而 fnSaveLogToDB 首行就是 if not gIsSaveLogToDB then Exit —— 不发这条命令，消费记录一条都不会写库。
            // 回包通道（Chg_Status=1）的对应分支是空操作且写日志无条件，无需发送。
            // 收集端通道只发不收，Send 写完立即返回，不会重现当初干等 5 秒回包超时。
            var channels = MocService.ResolveNoReplyChannels(db);
            var sent = 0;
            var failed = new List<string>();
            foreach (var addr in channels)
            {
                var result = MocCommand.Send(addr, enabled ? "ShowLog" : "StopLog", string.Empty, false, null, "MocState", 5);
                if (result.ok) sent++;
                else failed.Add(addr.host + ":" + addr.port + " " + result.message);
            }
            var commandMessage = channels.Count == 0
                ? "XF_Collect 未配置收集端通道，仅记录了本端展示开关；收集端不会写入日志"
                : sent == channels.Count
                    ? string.Format("已通知 {0} 个收集端通道{1}写日志", sent, enabled ? "开始" : "停止")
                    : string.Format("已通知 {0}/{1} 个收集端通道", sent, channels.Count)
                      + (failed.Count > 0 ? "；失败：" + string.Join("；", failed) : "");

            BsAudit.Log("consume-mocstate", "log-switch", "config", "ISSHOWXFLOG", null, new { enabled });

            return BsApi.Ok(new
            {
                enabled,
                cleaned,
                commandMessage,
                message = enabled ? "已开启实时消费日志" : "已暂停实时消费日志",
            });
        }

        /* ---------------- 内部实现 ---------------- */

        /// <summary>建作业并立刻返回；执行在后台线程按台推进（文档 17.8）。</summary>
        private IHttpActionResult Accept(ConsumeMocListRequest request, string actionName, string jobName, int subType, bool increment)
        {
            var mocNos = (request == null || request.MocNos == null ? new List<string>() : request.MocNos)
                .Select(ConsumeRules.Trim).Where(no => no.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (mocNos.Count == 0) return BsApi.BadRequest("请先勾选需要操作的终端");

            var db = OpenDb();

            var exist = db.Query<ConsumeCodeRow>(@"
SELECT MOC_No AS code, MOC_Name AS name FROM dbo.ST_MOC
 WHERE System_No = 'SF' AND MOC_No IN (" + InList(mocNos) + ")");
            var found = new HashSet<string>(exist.Select(row => ConsumeRules.Trim(row.code)), StringComparer.Ordinal);
            var missing = mocNos.Where(no => !found.Contains(no)).ToList();
            if (missing.Count > 0)
                return BsApi.Fail((System.Net.HttpStatusCode)400, "40404", "以下终端不存在：" + string.Join("、", missing.Take(10)));

            // 模型 4 与 CS 的拦截保持一致：只在“上传人员”时拦，名单下发本身可用
            if (actionName == "PushList" && increment && mocNos.Count > 1)
            {
                var needAsk = db.Query<ConsumeCodeRow>(@"
SELECT MOC_No AS code, CONVERT(varchar(10), ISNULL(KQ_UseType, 0)) AS name FROM dbo.ST_MOC
 WHERE System_No = 'SF' AND MOC_No IN (" + InList(mocNos) + ")")
                    .Any(row =>
                    {
                        int type;
                        return ConsumeMoc.AskIncrement(int.TryParse(row.name, out type) ? type : 0);
                    });
                if (needAsk && (request == null || request.ConfirmIncrement != true))
                    return BsApi.Fail((System.Net.HttpStatusCode)409, "40406",
                        "勾选的终端中含人脸/手持/掌静脉机型，请先确认全量或增量下发（含机型 4、5、6、7、8、9、10、11）");
            }

            var busyMocs = db.Query<ConsumeCodeRow>(@"
SELECT i.MOC_No AS code, j.Job_Name AS name
  FROM dbo.BS_MaintJobItem i
  JOIN dbo.BS_MaintJob j ON j.Job_ID = i.Job_ID
 WHERE i.Status = 1 AND i.MOC_No IN (" + InList(mocNos) + ")")
                .Select(row => ConsumeRules.Trim(row.code)).Where(no => no.Length > 0).Distinct().ToList();
            if (busyMocs.Count > 0)
                return BsApi.Fail((System.Net.HttpStatusCode)409, "40405", "以下终端有进行中的作业，请等待完成：" + string.Join("、", busyMocs));

            var parameterJson = JsonConvert.SerializeObject(new
            {
                mocNos,
                increment,
                action = actionName,
                docJobType = 31,
            });

            // 逐台明细的互斥由 BS_MocExt.Sync_Lock 在执行时保证，
            // 这里只负责受理并把作业交给后台，避免请求被 60 秒级别的硬件等待拖住
            var jobId = MocJob.Create(db, actionName, jobName, subType, mocNos, parameterJson, CurrentUser);
            MocJob.Start(jobId, actionName, increment, "MocState");

            BsAudit.Log("consume-mocstate", actionName, "maintjob", jobId.ToString(CultureInfo.InvariantCulture),
                null, new { mocNos, increment });

            return BsApi.Ok(new
            {
                jobId,
                mocTotal = mocNos.Count,
                increment,
                message = string.Format(CultureInfo.InvariantCulture, "{0} 台终端已受理，正在逐台执行", mocNos.Count),
                jobUrl = "/api/consume/terminal-state/jobs/" + jobId.ToString(CultureInfo.InvariantCulture),
            });
        }

        private static object SummaryOf(SqlSession db)
        {
            var online = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_MOC
 WHERE System_No = 'SF' AND ISNULL(MOC_Type, 'MOC') <> 'MDC' AND ISNULL(Comm_Status, 0) = 1");
            var total = db.ScalarInt(@"
SELECT COUNT(1) FROM dbo.ST_MOC
 WHERE System_No = 'SF' AND ISNULL(MOC_Type, 'MOC') <> 'MDC'");
            var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJobItem WHERE Status = 1");

            return new
            {
                online,
                offline = total - online,
                total,
                runningMocs = running,
                text = string.Format(CultureInfo.InvariantCulture, "联机 {0} 台 / 共 {1} 台", online, total),
            };
        }

        private static string DescribeAddress(SqlSession db)
        {
            string error;
            var address = MocService.Resolve(db, out error);
            if (address == null) return error ?? "无法确定消费服务地址";
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1}（{2}）", address.host, address.port, address.source);
        }

        private static void Fill(ConsumeMocStateRow item, Dictionary<int, string> modeLabels)
        {
            item.useTypeLabel = ConsumeMoc.Label(item.useType);
            item.commStatusText = item.commStatus == 1 ? "联机" : "脱机";
            // 页面“下发结果”显示本页最近一次作业的真实结果，不再用 ST_MOC.Download_Status：
            // 该字段只在成功时置 1、多个模块共用，进行中/失败都看不出来。
            switch (item.lastJobStatus)
            {
                case null: item.lastJobText = "未下发"; break;
                case 0: item.lastJobText = "待执行"; break;
                case 1: item.lastJobText = "执行中"; break;
                case 2: item.lastJobText = "成功"; break;
                case 3: item.lastJobText = "失败"; break;
                case 4: item.lastJobText = "已取消"; break;
                case 5: item.lastJobText = "待人工"; break;
                default: item.lastJobText = "未知"; break;
            }
            if (!modeLabels.ContainsKey(item.consumeMode))
            {
                item.consumeModeText = "模式" + item.consumeMode.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                item.consumeModeText = modeLabels[item.consumeMode];
            }

            item.busy = item.runningJobs > 0 || MocJob.IsBusy(item.commContent);
            item.busyText = item.runningJobs > 0 ? "下发中" : (MocJob.IsBusy(item.commContent) ? "CS 端操作中" : null);
            item.staleState = item.lastStateTime.HasValue && item.lastStateTime.Value < DateTime.Now.AddDays(-3);
        }

        private static string SubTypeText(int subType)
        {
            switch (subType)
            {
                case MocJob.SubPushParam: return "下传参数";
                case MocJob.SubPushList: return "下传名单";
                case MocJob.SubCollectOffline: return "收集脱机记录";
                case MocJob.SubUploadCache: return "提交消费记录";
                default: return "未分类";
            }
        }

        private static string ActionOfSubType(int subType)
        {
            switch (subType)
            {
                case MocJob.SubPushParam: return "PushParam";
                case MocJob.SubPushList: return "PushList";
                case MocJob.SubCollectOffline: return "CollectOffline";
                case MocJob.SubUploadCache: return "UploadCache";
                default: return "PushParam";
            }
        }

        private static string ItemStatusText(int status)
        {
            switch (status)
            {
                case 0: return "待执行";
                case 1: return "执行中";
                case 2: return "成功";
                case 3: return "失败";
                case 4: return "取消";
                default: return "未知";
            }
        }

        private static string JobStatusText(int status)
        {
            switch (status)
            {
                case 0: return "待执行";
                case 1: return "执行中";
                case 2: return "已完成";
                case 3: return "失败";
                case 4: return "已取消";
                default: return "未知";
            }
        }

        private static string ParseAction(string jobName)
        {
            var text = jobName ?? string.Empty;
            if (text.IndexOf("名单", StringComparison.Ordinal) >= 0) return "PushList";
            if (text.IndexOf("脱机", StringComparison.Ordinal) >= 0) return "CollectOffline";
            return "PushParam";
        }

        private static string InList(IEnumerable<string> values)
        {
            return string.Join(",", values.Select(value => "'" + value.Replace("'", "''") + "'"));
        }
    }

    public class ConsumeMocStateRow
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string areaNo { get; set; }
        public string areaName { get; set; }
        public string mocType { get; set; }
        public int useType { get; set; }
        public string useTypeLabel { get; set; }
        public int consumeMode { get; set; }
        public string consumeModeText { get; set; }
        public string ipAddr { get; set; }
        public string addr485 { get; set; }
        public string comNo { get; set; }
        public int commStatus { get; set; }
        public string commStatusText { get; set; }
        public string commContent { get; set; }
        public int? downloadStatus { get; set; }
        public string downloadText { get; set; }
        public DateTime? downloadTime { get; set; }
        /// <summary>本页最近一次 mocstate 作业的真实结果，替代共用且只记成功的 Download_Status。</summary>
        public int? lastJobStatus { get; set; }
        public string lastJobName { get; set; }
        public string lastJobMessage { get; set; }
        public DateTime? lastJobTime { get; set; }
        public string lastJobTaskNo { get; set; }
        public string lastJobText { get; set; }
        public int isSel { get; set; }
        public DateTime? lastStateTime { get; set; }
        public bool staleState { get; set; }
        public bool enabled { get; set; }
        public int runningJobs { get; set; }
        public int? runningJobId { get; set; }
        public bool busy { get; set; }
        public string busyText { get; set; }
    }

    public class ConsumeMocJobRow
    {
        public int jobId { get; set; }
        public string jobName { get; set; }
        /// <summary>动作子类型：1 参数、2 名单、3 收集脱机、4 提交缓存（0 表示老数据未记）。</summary>
        public int subType { get; set; }
        public string subTypeText { get; set; }
        public int status { get; set; }
        public string statusText { get; set; }
        public int progress { get; set; }
        public string message { get; set; }
        public string paramsJson { get; set; }
        public string createUser { get; set; }
        public DateTime? createTime { get; set; }
        public DateTime? startTime { get; set; }
        public DateTime? finishTime { get; set; }
    }

    public class ConsumeMocJobItemView
    {
        public long itemId { get; set; }
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public int status { get; set; }
        public string statusText { get; set; }
        public string message { get; set; }
        public int retryCount { get; set; }
        public DateTime? startTime { get; set; }
        public DateTime? finishTime { get; set; }
    }

    public class ConsumeMocActionRequest
    {
        public List<string> MocNos { get; set; }
    }

    public class ConsumeMocListRequest : ConsumeMocActionRequest
    {
        public bool? Increment { get; set; }
        public bool? ConfirmIncrement { get; set; }
    }

    public class ConsumeMocLogSwitchRequest
    {
        public bool? Enabled { get; set; }
    }
}

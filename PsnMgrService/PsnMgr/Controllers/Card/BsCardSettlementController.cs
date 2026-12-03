using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 卡务中心 - 财务结算（只读部分）。结算口径完全复用 CS 的 uFinancialSettle，
    /// BS 只读 ST_Settle 求上次结算日期、展示门禁状态与结算记录；建单与回填在
    /// /api/system/maintenance/settle 下（与设计文档接口清单一致）。
    /// </summary>
    [RoutePrefix("api/card/settlement")]
    public class BsCardSettlementController : ApiController
    {
        /// <summary>GET api/card/settlement/last-date：上次结算日期与本次可结算区间。</summary>
        [HttpGet]
        [Route("last-date")]
        [BsRequire("card:settlement:view", "system:maintain:view")]
        public IHttpActionResult LastDate()
        {
            using (var db = SqlAccess.Open())
            {
                var minDays = SysConfigStore.GetInt("Settle.MinDaysBefore", 5);
                var last = SettlementStore.LastSettleDate(db);
                var today = DateTime.Today;
                var earliest = today.AddDays(-minDays);
                var nextFrom = (last ?? earliest).AddDays(1);

                return BsApi.Ok(new
                {
                    lastDate = last.HasValue ? last.Value.ToString("yyyy-MM-dd") : null,
                    hasLast = last.HasValue,
                    nextFrom = nextFrom.ToString("yyyy-MM-dd"),
                    earliestCutoff = earliest.ToString("yyyy-MM-dd"),
                    minDaysBefore = minDays,
                    tableExists = SettlementStore.SettleTableExists(db),
                    message = last.HasValue
                        ? string.Format(CultureInfo.InvariantCulture, "上次结算日期 {0:yyyy-MM-dd}，本次从 {1:yyyy-MM-dd} 起算",
                            last.Value, nextFrom)
                        : "未查到历史结算记录，首次结算需在 CS 结算程序中执行",
                });
            }
        }

        /// <summary>GET api/card/settlement/gates：四项门禁实时状态。</summary>
        [HttpGet]
        [Route("gates")]
        [BsRequire("card:settlement:view", "system:maintain:view")]
        public IHttpActionResult Gates()
        {
            using (var db = SqlAccess.Open())
            {
                var minDays = SysConfigStore.GetInt("Settle.MinDaysBefore", 5);
                var validHours = SysConfigStore.GetInt("Backup.ValidHours", 24);
                var last = SettlementStore.LastSettleDate(db);
                var today = DateTime.Today;

                var maintenanceMode = SysConfigStore.IsMaintenanceMode(db);
                // 早期库可能还没有维护作业表（update.sql 第 13 节），先判存在再统计，避免整页 500
                var hasJobTable = TableExists(db, "dbo.BS_MaintJob");
                var runningJobs = hasJobTable
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_MaintJob WHERE Status = 1")
                    : 0;

                // ST_UserInfo 不一定存在（早期库），先判存在再统计，避免整页 500。
                var hasUserTable = db.ScalarInt(
                    "SELECT CASE WHEN OBJECT_ID('dbo.ST_UserInfo', 'U') IS NULL THEN 0 ELSE 1 END") == 1;
                var activeSessions = hasUserTable
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_UserInfo WHERE Is_Using = 1 AND Login_Time > DATEADD(hour, -24, GETDATE())")
                    : 0;

                var backup = hasJobTable
                    ? db.QuerySingle<BackupPoint>(
                        @"SELECT TOP 1 Job_ID AS jobId, Job_Name AS jobName, Finish_Time AS finishTime
                            FROM dbo.BS_MaintJob WHERE Job_Type = 'backup' AND Status = 2
                           ORDER BY Job_ID DESC")
                    : null;

                double? backupAgeHours = backup == null || !backup.finishTime.HasValue
                    ? (double?)null
                    : Math.Round((DateTime.Now - backup.finishTime.Value).TotalHours, 1);
                var backupValid = backupAgeHours.HasValue && backupAgeHours.Value <= validHours;
                var pending = TableExists(db, "dbo.BS_SettleRun")
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_SettleRun WHERE Status = 1")
                    : 0;
                var nextFrom = (last ?? today.AddDays(-minDays)).AddDays(1);

                var items = new List<object>
                {
                    new
                    {
                        key = "maintenance",
                        name = "维护模式已开启",
                        passed = maintenanceMode,
                        detail = maintenanceMode ? "已开启" : "未开启，请先到数据备份页开启维护模式",
                        action = "/card/backup",
                    },
                    new
                    {
                        key = "backup",
                        name = "已完成有效备份",
                        passed = backupValid,
                        detail = !hasJobTable
                            ? "维护作业表 BS_MaintJob 未安装，请先执行数据库升级脚本"
                            : backup == null
                            ? "暂无成功的备份记录"
                            : string.Format(CultureInfo.InvariantCulture,
                                "最近成功备份：作业 {0}，{1:yyyy-MM-dd HH:mm}（{2} 小时前，有效期 {3} 小时）",
                                backup.jobId, backup.finishTime, backupAgeHours, validHours),
                        action = "/card/backup",
                    },
                    new
                    {
                        key = "session",
                        name = "CS 端已全部退出",
                        passed = activeSessions == 0,
                        detail = activeSessions == 0 ? "无活跃会话" : "仍有 " + activeSessions + " 个 24 小时内活跃会话",
                        action = (string)null,
                    },
                    new
                    {
                        key = "job",
                        name = "无运行中的维护作业",
                        passed = runningJobs == 0,
                        detail = runningJobs == 0 ? "空闲" : "有 " + runningJobs + " 个作业正在运行",
                        action = "/card/backup",
                    },
                };

                return BsApi.Ok(new
                {
                    minDaysBefore = minDays,
                    earliestCutoff = today.AddDays(-minDays).ToString("yyyy-MM-dd"),
                    lastDate = last.HasValue ? last.Value.ToString("yyyy-MM-dd") : null,
                    nextFrom = nextFrom.ToString("yyyy-MM-dd"),
                    confirmText = SysConfigStore.Get(db, "Settle.ConfirmText") ?? "确认结算",
                    backupValidHours = validHours,
                    items = items,
                    pendingRuns = pending,
                });
            }
        }

        /// <summary>GET api/card/settlement/runs：结算执行记录。</summary>
        [HttpGet]
        [Route("runs")]
        [BsRequire("card:settlement:view", "system:maintain:view")]
        public IHttpActionResult Runs(int page = 1, int pageSize = 20)
        {
            page = Math.Max(1, page);
            if (pageSize <= 0) pageSize = 20;
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                int total;
                var items = SettlementStore.List(db, page, pageSize, out total);
                return BsApi.Ok(new
                {
                    total = total,
                    page = page,
                    pageSize = pageSize,
                    items = items.Select(r => new
                    {
                        runId = r.Run_ID,
                        settleDate = r.Settle_Date.HasValue ? r.Settle_Date.Value.ToString("yyyy-MM-dd") : null,
                        fromDate = r.From_Date.HasValue ? r.From_Date.Value.ToString("yyyy-MM-dd") : null,
                        toDate = r.To_Date.HasValue ? r.To_Date.Value.ToString("yyyy-MM-dd") : null,
                        runMode = r.Run_Mode,
                        status = r.Status,
                        statusText = StatusText(r.Status),
                        personCount = r.Person_Count ?? 0,
                        supplyTotal = ReportText.Money(r.Supply_Total ?? 0m),
                        consumeTotal = ReportText.Money(r.Consume_Total ?? 0m),
                        jobId = r.Job_ID,
                        message = r.Message,
                        createUser = r.Create_User,
                        createTime = ReportText.Time(r.Create_Time),
                        finishTime = ReportText.Time(r.Finish_Time),
                        canBackfill = r.Status == 1,
                    }).ToList(),
                });
            }
        }

        /// <summary>GET api/card/settlement/summary：结算累计视图（ST_PersonAccount 汇总，只读核对用）。</summary>
        [HttpGet]
        [Route("summary")]
        [BsRequire("card:settlement:view", "system:maintain:view")]
        public IHttpActionResult Summary(string deptNos = null)
        {
            using (var db = SqlAccess.Open())
            {
                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.ST_PersonAccount', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
                    return BsApi.Fail(HttpStatusCode.NotFound, "40411", "未安装 ST_PersonAccount，无法核对结算累计");

                var parameters = new List<SqlParameter>();
                var where = new System.Text.StringBuilder("ISNULL(P.Is_Del, 0) = 0");
                var depts = (deptNos ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                if (depts.Count > 0)
                {
                    var names = new List<string>();
                    for (var i = 0; i < depts.Count; i++)
                    {
                        names.Add("@d" + i);
                        parameters.Add(SqlSession.P("@d" + i, depts[i]));
                    }
                    where.Append(" AND D.Dept_No IN (" + string.Join(", ", names) + ")");
                }

                var row = db.QuerySingle<AccountTotal>(
                    @"SELECT COUNT(1) AS personCount,
                             ISNULL(SUM(ISNULL(A.Supply_Fund, 0)), 0) AS supply,
                             ISNULL(SUM(ISNULL(A.Take_Fund, 0)), 0) AS take,
                             ISNULL(SUM(ISNULL(A.XF_ConsumeFund, 0) + ISNULL(A.EM_ConsumeFund, 0)), 0) AS consume,
                             ISNULL(SUM(ISNULL(A.Subsidy_Fund, 0)), 0) AS subsidy,
                             ISNULL(SUM(ISNULL(A.Account_Balance, 0)), 0) AS balance
                        FROM dbo.ST_Person P
                        JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                        LEFT JOIN dbo.ST_PersonAccount A ON A.Person_ID = P.Person_ID
                       WHERE " + where, parameters.ToArray());

                var last = SettlementStore.LastSettleDate(db);
                return BsApi.Ok(new
                {
                    personCount = row == null ? 0 : row.personCount,
                    supply = ReportText.Money(row == null ? 0m : row.supply),
                    take = ReportText.Money(row == null ? 0m : row.take),
                    consume = ReportText.Money(row == null ? 0m : row.consume),
                    subsidy = ReportText.Money(row == null ? 0m : row.subsidy),
                    balance = ReportText.Money(row == null ? 0m : row.balance),
                    minDaysBefore = SysConfigStore.GetInt("Settle.MinDaysBefore", 5),
                    lastDate = last.HasValue ? last.Value.ToString("yyyy-MM-dd") : null,
                });
            }
        }

        private static string StatusText(byte status)
        {
            switch (status)
            {
                case 1: return "待 CS 执行";
                case 2: return "已完成";
                case 3: return "失败";
                default: return "未知";
            }
        }

        /// <summary>表是否存在：早期库缺少维护作业表时，门户页需要降级而不是报错</summary>
        private static bool TableExists(SqlSession db, string name)
        {
            return db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@name, 'U') IS NULL THEN 0 ELSE 1 END",
                SqlSession.P("@name", name)) == 1;
        }

        private sealed class BackupPoint
        {
            public int jobId { get; set; }
            public string jobName { get; set; }
            public DateTime? finishTime { get; set; }
        }

        private sealed class AccountTotal
        {
            public int personCount { get; set; }
            public decimal supply { get; set; }
            public decimal take { get; set; }
            public decimal consume { get; set; }
            public decimal subsidy { get; set; }
            public decimal balance { get; set; }
        }
    }
}

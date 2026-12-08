using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Bs
{
    /* =====================================================================
     * 结算与报表 导出与任务（.NET Framework 版）
     * 3.5 小同步大异步：行数 ≤ Report.Export.SyncLimit 直接返回文件流；
     *     超过时写 BS_ReportJob（状态 0 排队），前端轮询 /jobs/{jobNo} 后下载。
     * 11.3 状态机：0 排队 → 1 生成中 → 2 成功 / 3 失败；0 → 4 取消。
     * 执行器单线程、按批读取，避免大查询占满连接池（12.2）。
     * ===================================================================== */

    /// <summary>导出前置校验失败（面向用户的提示）。</summary>
    public sealed class ReportExportException : Exception
    {
        public string Code { get; private set; }

        public ReportExportException(string code, string message) : base(message)
        {
            Code = code;
        }
    }

    /// <summary>报表导出：行集拼装、xlsx 生成、任务执行。</summary>
    public static class CardReportExport
    {
        public const int DefaultSyncLimit = 2000;
        public const int DefaultMaxRows = 50000;

        /// <summary>把一张报表拼成 xlsx 行集：标题、查询条件、列名、数据、合计（3.5）。</summary>
        public static List<string[]> BuildSheet(ReportPayload payload, ReportQuery query)
        {
            var rows = new List<string[]>();
            var title = payload.ReportName;
            if (!string.IsNullOrWhiteSpace(payload.Basis)) title += "（" + payload.Basis + "）";
            rows.Add(new[] { title });
            rows.Add(new[] { query.ConditionText(payload.Basis) });
            rows.Add(payload.Columns.Select(column => ReportUtil.Text(ReportUtil.Val(column, "title"))).ToArray());

            var moneyKeys = payload.Columns
                .Where(column => ReportUtil.Text(ReportUtil.Val(column, "type")) == "money")
                .Select(column => ReportUtil.Text(ReportUtil.Val(column, "key")))
                .ToList();

            foreach (var row in payload.Rows)
            {
                rows.Add(payload.Columns.Select(column =>
                {
                    var key = ReportUtil.Text(ReportUtil.Val(column, "key"));
                    var value = ReportUtil.Val(row, key);
                    if (value == null) return string.Empty;
                    if (moneyKeys.Contains(key)) return ReportUtil.MoneyText(value);
                    if (value is DateTime)
                        return ((DateTime)value).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    return ReportUtil.Text(value);
                }).ToArray());
            }

            var sumKeys = ReportUtil.SumKeys(payload.Columns);
            if (sumKeys.Count > 0 && payload.Summary != null)
            {
                var summaryRow = new string[payload.Columns.Count];
                for (var i = 0; i < summaryRow.Length; i++) summaryRow[i] = string.Empty;
                summaryRow[0] = "合计";
                for (var i = 0; i < payload.Columns.Count; i++)
                {
                    var key = ReportUtil.Text(ReportUtil.Val(payload.Columns[i], "key"));
                    if (!sumKeys.Contains(key)) continue;
                    var value = ReportUtil.Val(payload.Summary, key);
                    summaryRow[i] = moneyKeys.Contains(key) ? ReportUtil.MoneyText(value) : ReportUtil.Text(value);
                }
                rows.Add(summaryRow);
            }

            // 会计出纳：押金卡费子表接在收支汇总之后，各自带表头（同一工作表，便于对照）
            object foregiftRaw;
            object foregiftColumnsRaw;
            if (payload.Extra.TryGetValue("foregiftRows", out foregiftRaw)
                && payload.Extra.TryGetValue("foregiftColumns", out foregiftColumnsRaw)
                && foregiftRaw is List<Dictionary<string, object>>
                && foregiftColumnsRaw is List<Dictionary<string, object>>)
            {
                var foregiftRows = (List<Dictionary<string, object>>)foregiftRaw;
                var foregiftColumns = (List<Dictionary<string, object>>)foregiftColumnsRaw;
                rows.Add(new string[0]);
                rows.Add(new[] { "押金卡费（按卡类）" });
                rows.Add(foregiftColumns.Select(column => ReportUtil.Text(ReportUtil.Val(column, "title"))).ToArray());
                var foregiftMoneyKeys = foregiftColumns
                    .Where(column => ReportUtil.Text(ReportUtil.Val(column, "type")) == "money")
                    .Select(column => ReportUtil.Text(ReportUtil.Val(column, "key")))
                    .ToList();
                foreach (var row in foregiftRows)
                {
                    rows.Add(foregiftColumns.Select(column =>
                    {
                        var key = ReportUtil.Text(ReportUtil.Val(column, "key"));
                        var value = ReportUtil.Val(row, key);
                        if (value == null) return string.Empty;
                        return foregiftMoneyKeys.Contains(key) ? ReportUtil.MoneyText(value) : ReportUtil.Text(value);
                    }).ToArray());
                }
                var foregiftSummary = ForegiftSummary(payload.Extra);
                if (foregiftSummary != null)
                {
                    var summaryRow = new string[foregiftColumns.Count];
                    for (var i = 0; i < summaryRow.Length; i++)
                    {
                        var key = ReportUtil.Text(ReportUtil.Val(foregiftColumns[i], "key"));
                        summaryRow[i] = foregiftMoneyKeys.Contains(key)
                            ? ReportUtil.MoneyText(ReportUtil.Val(foregiftSummary, key))
                            : string.Empty;
                    }
                    summaryRow[0] = "合计";
                    rows.Add(summaryRow);
                }
            }

            if (payload.Notes.Count > 0)
            {
                rows.Add(new string[0]);
                foreach (var note in payload.Notes) rows.Add(new[] { note });
            }
            return rows;
        }

        private static Dictionary<string, object> ForegiftSummary(Dictionary<string, object> extra)
        {
            object value;
            return extra.TryGetValue("foregiftSummary", out value) ? value as Dictionary<string, object> : null;
        }

        /// <summary>报表标识 → 中文名（用于文件名与任务记录）。</summary>
        public static string ReportName(string reportKey)
        {
            if (reportKey == "card.report.cashier") return "会计出纳报表";
            if (reportKey == "card.report.balance") return "账户余额表";
            if (reportKey == "card.report.cardState") return "卡状态统计表";
            if (reportKey == "card.report.fundDetail") return "资金明细报表";
            if (reportKey == "card.report.roster") return "人员花名册";
            return "报表";
        }

        /// <summary>文件名：报表名_起止_生成时间.xlsx（3.5）</summary>
        public static string FileName(string reportKey, ReportQuery query, bool sensitive)
        {
            var name = ReportName(reportKey);
            if (sensitive) name += "_敏感";
            var span = !string.IsNullOrWhiteSpace(query.From)
                ? query.From + "_" + query.To
                : (query.AsOf ?? DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return name + "_" + span.Replace("-", string.Empty) + "_" +
                   DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".xlsx";
        }

        /// <summary>导出时一次性取全部行；pageSize 上限由调用方按行数控制。</summary>
        public static ReportPayload Generate(SqlSession db, ReportScope scope, string reportKey, string viewMode,
            ReportQuery query)
        {
            var exportQuery = new ReportQuery
            {
                From = query.From,
                To = query.To,
                DeptNos = query.DeptNos,
                IncludeDeleted = query.IncludeDeleted,
                CashierNo = query.CashierNo,
                SubsidyAsCash = query.SubsidyAsCash,
                AsOf = query.AsOf,
                TypeNos = query.TypeNos,
                Mode = query.Mode,
                Compare = query.Compare,
                Direction = query.Direction,
                Keyword = query.Keyword,
                ViewColumns = query.ViewColumns,
                OnlyWithCard = query.OnlyWithCard,
                Types = query.Types,
                Page = 1,
                PageSize = 50000,
            };

            if (reportKey == "card.report.cashier") return CashierPayload(db, scope, exportQuery);
            if (reportKey == "card.report.balance")
                return string.Equals(viewMode, "detail", StringComparison.OrdinalIgnoreCase)
                    ? CardReportBiz.BalanceDetail(db, scope, exportQuery)
                    : CardReportBiz.BalanceSummary(db, scope, exportQuery);
            if (reportKey == "card.report.cardState") return CardReportBiz.CardState(db, scope, exportQuery);
            if (reportKey == "card.report.fundDetail") return CardReportBiz.FundDetail(db, scope, exportQuery);
            if (reportKey == "card.report.roster") return CardReportBiz.Roster(db, scope, exportQuery);
            throw new ReportExportException("40901", "未知报表：" + reportKey);
        }

        /// <summary>会计出纳导出：两张子表合并到一个工作表，用空行分隔（文档 3.5「内容结构固定」）。</summary>
        private static ReportPayload CashierPayload(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var result = CardReportBiz.Cashier(db, scope, query);
            var payload = result.Income;
            payload.Extra["foregiftRows"] = result.Foregift.Rows;
            payload.Extra["foregiftColumns"] = result.Foregift.Columns;
            payload.Extra["foregiftSummary"] = result.Foregift.Summary;
            return payload;
        }

        /// <summary>行数预估：汇总类报表不分页，其余按 Total 估算，用于判定同步/异步。</summary>
        public static int EstimateRows(SqlSession db, ReportScope scope, string reportKey, string viewMode,
            ReportQuery query)
        {
            if (reportKey == "card.report.cashier" || reportKey == "card.report.cardState")
            {
                // 汇总类报表行数受维度限制，一律同步
                return 0;
            }

            var probe = new ReportQuery
            {
                From = query.From,
                To = query.To,
                DeptNos = query.DeptNos,
                IncludeDeleted = query.IncludeDeleted,
                CashierNo = query.CashierNo,
                SubsidyAsCash = query.SubsidyAsCash,
                AsOf = query.AsOf,
                TypeNos = query.TypeNos,
                Mode = query.Mode,
                Compare = query.Compare,
                Direction = query.Direction,
                Keyword = query.Keyword,
                ViewColumns = query.ViewColumns,
                OnlyWithCard = query.OnlyWithCard,
                Types = query.Types,
                Page = 1,
                PageSize = 1,
            };
            if (reportKey == "card.report.balance") return CardReportBiz.BalanceDetail(db, scope, probe).Total;
            if (reportKey == "card.report.fundDetail") return CardReportBiz.FundDetail(db, scope, probe).Total;
            if (reportKey == "card.report.roster") return CardReportBiz.Roster(db, scope, probe).Total;
            return 0;
        }

        public static int SyncLimit(SqlSession db)
        {
            return Math.Max(1, CardLookup.ConfigInt(db, "Report.Export.SyncLimit", DefaultSyncLimit));
        }

        public static int MaxRows(SqlSession db)
        {
            return Math.Max(1, CardLookup.ConfigInt(db, "Report.Export.MaxRows", DefaultMaxRows));
        }

        /// <summary>导出根目录：参数 Report.Export.Path，缺省为站点目录下的 ReportExport。</summary>
        public static string ExportDirectory(SqlSession db)
        {
            var configured = CardLookup.ConfigValue(db, "Report.Export.Path", string.Empty);
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ReportExport");
        }

        /// <summary>含敏感字段的报表导出文件名加 _敏感 后缀（12.3）</summary>
        public static bool IsSensitive(string reportKey)
        {
            return reportKey == "card.report.roster"
                   || reportKey == "card.report.fundDetail"
                   || reportKey == "card.report.balance";
        }
    }

    /// <summary>导出任务：创建、查询、执行。执行器为进程内单线程，避免把 OLTP 库拖垮。</summary>
    public static class ReportJobService
    {
        private static readonly object KickLock = new object();
        private static bool _running;

        public static string NewJobNo(SqlSession db)
        {
            var prefix = "RPT" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var seq = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_ReportJob WHERE Job_No LIKE @p",
                SqlSession.P("@p", prefix + "%")) + 1;
            return prefix + seq.ToString("000", CultureInfo.InvariantCulture);
        }

        public static ReportJobRow Create(SqlSession db, string reportKey, string viewMode, ReportQuery query,
            string userNo, int rowCount)
        {
            var jobNo = NewJobNo(db);
            var name = CardReportExport.ReportName(reportKey);
            db.Exec(@"
INSERT INTO dbo.BS_ReportJob (Job_No, Report_Key, Report_Name, Param_Json, View_Mode, Status, Row_Count, Create_User, Create_Time)
VALUES (@no, @key, @name, @param, @mode, 0, @rows, @user, GETDATE())",
                SqlSession.P("@no", jobNo),
                SqlSession.P("@key", reportKey),
                SqlSession.P("@name", name),
                SqlSession.P("@param", query.ToJson()),
                SqlSession.P("@mode", viewMode),
                SqlSession.P("@rows", rowCount),
                SqlSession.P("@user", userNo));

            var job = Get(db, jobNo);
            Kick();
            return job;
        }

        public static ReportJobRow Get(SqlSession db, string jobNo)
        {
            var row = db.QuerySingleRow(@"
SELECT Job_No AS jobNo, Report_Key AS reportKey, Report_Name AS reportName, Param_Json AS paramJson,
       View_Mode AS viewMode, Status AS status, Row_Count AS rowCount, File_Name AS fileName,
       File_Path AS filePath, File_Size AS fileSize, Error_Msg AS errorMsg, Create_User AS createUser,
       Create_Time AS createTime, Start_Time AS startTime, Finish_Time AS finishTime, Expire_Time AS expireTime
  FROM dbo.BS_ReportJob WHERE Job_No = @no", SqlSession.P("@no", jobNo));
            if (row == null) return null;

            var job = new ReportJobRow();
            job.JobNo = ReportUtil.Text(ReportUtil.Val(row, "jobNo"));
            job.ReportKey = ReportUtil.Text(ReportUtil.Val(row, "reportKey"));
            job.ReportName = ReportUtil.Text(ReportUtil.Val(row, "reportName"));
            job.ParamJson = ReportUtil.Text(ReportUtil.Val(row, "paramJson"));
            job.ViewMode = ReportUtil.Text(ReportUtil.Val(row, "viewMode"));
            job.Status = ReportUtil.Int(ReportUtil.Val(row, "status"));
            job.RowCount = ReportUtil.Int(ReportUtil.Val(row, "rowCount"));
            job.FileName = ReportUtil.Text(ReportUtil.Val(row, "fileName"));
            job.FilePath = ReportUtil.Text(ReportUtil.Val(row, "filePath"));
            job.FileSize = ReportUtil.Int(ReportUtil.Val(row, "fileSize"));
            job.ErrorMsg = ReportUtil.Text(ReportUtil.Val(row, "errorMsg"));
            job.CreateUser = ReportUtil.Text(ReportUtil.Val(row, "createUser"));
            job.CreateTime = ToNullableDate(ReportUtil.Val(row, "createTime"));
            job.StartTime = ToNullableDate(ReportUtil.Val(row, "startTime"));
            job.FinishTime = ToNullableDate(ReportUtil.Val(row, "finishTime"));
            job.ExpireTime = ToNullableDate(ReportUtil.Val(row, "expireTime"));
            return job;
        }

        private static DateTime? ToNullableDate(object value)
        {
            return value is DateTime ? (DateTime)value : (DateTime?)null;
        }

        public static bool Cancel(SqlSession db, string jobNo, string userNo)
        {
            // 只有排队中的任务可取消；生成中强杀会留半截文件（11.3）
            return db.Exec("UPDATE dbo.BS_ReportJob SET Status = 4, Finish_Time = GETDATE() " +
                           "WHERE Job_No = @no AND Create_User = @user AND Status = 0",
                SqlSession.P("@no", jobNo), SqlSession.P("@user", userNo)) > 0;
        }

        /// <summary>唤醒执行器：进程内单线程，重复调用只保留一个在跑的实例。</summary>
        public static void Kick()
        {
            lock (KickLock)
            {
                if (_running) return;
                _running = true;
            }
            Task.Run(() =>
            {
                try
                {
                    RunPending();
                }
                catch
                {
                    // 执行器异常不影响查询；失败任务在记录里已有 Error_Msg
                }
                finally
                {
                    lock (KickLock)
                    {
                        _running = false;
                    }
                }
            });
        }

        private static void RunPending()
        {
            for (var guard = 0; guard < 5; guard++)
            {
                string jobNo = null;
                using (var db = SqlAccess.Open())
                {
                    var raw = db.Scalar("SELECT TOP 1 Job_No FROM dbo.BS_ReportJob WHERE Status = 0 ORDER BY Create_Time");
                    jobNo = raw as string;
                    if (string.IsNullOrEmpty(jobNo)) return;

                    // 条件更新抢占，避免多实例重复执行同一任务
                    var taken = db.Exec("UPDATE dbo.BS_ReportJob SET Status = 1, Start_Time = GETDATE() " +
                                        "WHERE Job_No = @no AND Status = 0", SqlSession.P("@no", jobNo));
                    if (taken == 0) continue;
                }
                Execute(jobNo);
            }
        }

        private static void Execute(string jobNo)
        {
            try
            {
                using (var db = SqlAccess.Open())
                {
                    var job = Get(db, jobNo);
                    if (job == null) return;

                    var query = ReportQuery.FromJson(job.ParamJson);
                    var scope = ReportScope.Build(db, job.CreateUser ?? string.Empty, query.DeptNos);
                    var payload = CardReportExport.Generate(db, scope, job.ReportKey, job.ViewMode, query);
                    var sheetRows = CardReportExport.BuildSheet(payload, query);
                    var bytes = CardXlsx.Build(payload.ReportName, sheetRows, null);

                    var directory = CardReportExport.ExportDirectory(db);
                    if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);

                    var fileName = CardReportExport.FileName(job.ReportKey, query,
                        CardReportExport.IsSensitive(job.ReportKey));
                    var path = Path.Combine(directory, jobNo + "_" + fileName);
                    File.WriteAllBytes(path, bytes);

                    db.Exec(@"
UPDATE dbo.BS_ReportJob
   SET Status = 2, Row_Count = @rows, File_Name = @name, File_Path = @path, File_Size = @size,
       Finish_Time = GETDATE(), Expire_Time = DATEADD(day, @days, GETDATE())
 WHERE Job_No = @no",
                        SqlSession.P("@rows", payload.Rows.Count),
                        SqlSession.P("@name", fileName),
                        SqlSession.P("@path", path),
                        SqlSession.P("@size", (long)bytes.Length),
                        SqlSession.P("@days", CardLookup.ConfigInt(db, "Report.Export.KeepDays", 7)),
                        SqlSession.P("@no", jobNo));
                }
            }
            catch (Exception ex)
            {
                try
                {
                    using (var db = SqlAccess.Open())
                    {
                        var message = ex.Message;
                        if (message.Length > 400) message = message.Substring(0, 400);
                        db.Exec("UPDATE dbo.BS_ReportJob SET Status = 3, Error_Msg = @msg, Finish_Time = GETDATE() WHERE Job_No = @no",
                            SqlSession.P("@msg", message), SqlSession.P("@no", jobNo));
                    }
                }
                catch
                {
                    // 记录失败原因的写入也失败时不再抛出，避免拖垮执行器
                }
            }
        }

        public static string StatusText(int status)
        {
            if (status == 0) return "排队";
            if (status == 1) return "生成中";
            if (status == 2) return "成功";
            if (status == 3) return "失败";
            if (status == 4) return "取消";
            return "未知";
        }
    }

    /// <summary>导出任务行。</summary>
    public sealed class ReportJobRow
    {
        public string JobNo { get; set; }
        public string ReportKey { get; set; }
        public string ReportName { get; set; }
        public string ParamJson { get; set; }
        public string ViewMode { get; set; }
        public int Status { get; set; }
        public int RowCount { get; set; }
        public string FileName { get; set; }
        public string FilePath { get; set; }
        public int FileSize { get; set; }
        public string ErrorMsg { get; set; }
        public string CreateUser { get; set; }
        public DateTime? CreateTime { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? FinishTime { get; set; }
        public DateTime? ExpireTime { get; set; }

        public ReportJobRow()
        {
            JobNo = string.Empty;
            ReportKey = string.Empty;
            ReportName = string.Empty;
            ParamJson = string.Empty;
            ViewMode = string.Empty;
            FileName = string.Empty;
            FilePath = string.Empty;
            ErrorMsg = string.Empty;
            CreateUser = string.Empty;
        }
    }
}

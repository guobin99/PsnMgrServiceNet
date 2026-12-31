using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 考勤年报表：跨账套累计视图（读 KQ_Yearly 全表）、账套集合查询、汇总预演与全表重建作业。
    /// 口径依据统计报表分册 6.x：BS 全表重建 DELETE FROM KQ_Yearly -> SUM(月报集合) GROUP BY Person_ID，
    /// Account_Code 写所选集合首个账套代号；与月报生成/修正通过同一把事务锁 KQ.Monthly.AccountLock 互斥。
    /// </summary>
    public static class KqReportYearly
    {
        public const string YearTotalReportType = "KqYearlyTotal";
        public const string YearlyReportType = "KqYearly";

        public static List<object> AccountsList(SqlSession db)
        {
            var rows = db.QueryRows(@"SELECT Account_Code, Account_Name, CONVERT(varchar(10),Date_Bgn,23) AS Date_Bgn,
 CONVERT(varchar(10),Date_End,23) AS Date_End, Account_Flag FROM dbo.KQ_Account ORDER BY Account_Code");
            return rows.Select(r =>
            {
                var flag = Att.Int(r["Account_Flag"]);
                return (object)new
                {
                    accountCode = Att.Trim(r["Account_Code"]),
                    accountName = Att.Trim(r["Account_Name"]),
                    accountFlag = flag,
                    flagText = Att.FlagText(flag),
                    isTransferred = flag == 1,
                    isActive = flag == 0,
                    dateBgn = Att.Trim(r["Date_Bgn"]),
                    dateEnd = Att.Trim(r["Date_End"])
                };
            }).ToList();
        }

        public static AttResult Accounts(string accountHeader, string userNo)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out _, "40930", "40932");
                if (err != null) return err;
                var list = AccountsList(db);
                var codes = list.Cast<object>().ToList();
                return AttResult.Success(new
                {
                    accounts = list,
                    items = list,
                    total = list.Count,
                    defaultAccounts = list.Select(x => (string)x.GetType().GetProperty("accountCode").GetValue(x)).ToList(),
                    runningJobId = RunningJobId(db, "YearTotal")
                });
            }
        }

        private static string RunningJobId(SqlSession db, string jobType)
        {
            var v = db.Scalar("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WHERE Job_Type=@t AND Status IN (0,1) ORDER BY Job_ID",
                SqlSession.P("@t", jobType));
            return v == null || v == DBNull.Value ? null : KqCommon.MakeJobId("rpt", Convert.ToInt64(v));
        }

        public static object LastTotalInfo(SqlSession db)
        {
            var r = db.QueryRows("SELECT TOP 1 Snapshot_ID, Accounts_Json, Row_Count, Checksum, Operator, Create_Time, Remark FROM dbo.BS_KqReportSnapshot WHERE Report_Type=@t ORDER BY Snapshot_ID DESC",
                SqlSession.P("@t", YearTotalReportType)).FirstOrDefault();
            if (r == null) return null;
            var accounts = new List<string>();
            var aj = Att.Trim(r["Accounts_Json"]);
            if (!string.IsNullOrWhiteSpace(aj))
            {
                if (aj.TrimStart().StartsWith("{"))
                {
                    var d = KqCommon.JsonParse<Dictionary<string, object>>(aj, null);
                    if (d != null && d.TryGetValue("accounts", out var av) && av != null)
                        accounts = ParseAccountsFromJsonToken(av);
                }
                else accounts = KqCommon.JsonParse<List<string>>(aj, new List<string>()) ?? new List<string>();
            }
            return new
            {
                snapshotId = Convert.ToInt64(r["Snapshot_ID"]),
                accounts = accounts.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList(),
                time = KqDataQuery.FormatDt(r["Create_Time"]),
                rowCount = Att.Int(r["Row_Count"]),
                checksum = Att.Trim(r["Checksum"]),
                @operator = Att.Trim(r["Operator"])
            };
        }

        private static List<string> ParseAccountsFromJsonToken(object token)
        {
            var json = token is System.Text.Json.JsonElement je ? je.GetRawText() : Convert.ToString(token);
            return KqCommon.JsonParse<List<string>>(json, new List<string>()) ?? new List<string>();
        }

        public static List<string> ResolveSelectedAccounts(SqlSession db, KqFilterRequest f, bool accountsExplicit, out AttResult err, bool allowDefaultAll = true)
        {
            err = null;
            f = f ?? new KqFilterRequest();
            var explicitlyGiven = accountsExplicit || f.Accounts != null;
            var allRows = db.QueryRows("SELECT Account_Code, Account_Flag, CONVERT(varchar(10),Date_Bgn,23) AS Date_Bgn, CONVERT(varchar(10),Date_End,23) AS Date_End FROM dbo.KQ_Account");
            var allCodes = allRows.Select(r => Att.Trim(r["Account_Code"])).Where(c => c.Length > 0).ToList();
            List<string> selected;
            if (explicitlyGiven)
            {
                selected = (f.Accounts ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
                if (selected.Count == 0)
                {
                    err = KqCommon.Err(400, "40989", "账套集合为空：请至少勾选一个账套");
                    return null;
                }
            }
            else
            {
                selected = allCodes;
                if (selected.Count == 0)
                {
                    err = KqCommon.Err(400, "40989", "系统尚未建立任何考勤账套，账套集合为空");
                    return null;
                }
            }
            var unknown = selected.Where(c => !allCodes.Contains(c)).ToList();
            if (unknown.Count > 0)
            {
                err = KqCommon.Err(400, "40980", "以下账套代号不存在：" + string.Join(",", unknown.Take(5)));
                return null;
            }
            return selected;
        }

        private static string BuildYearWhere(SqlSession db, string userNo, KqFilterRequest f, out Dictionary<string, object> p)
        {
            p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, f.DeptId, f.DeptIds, out var allowed, out var unrestricted, out _);
            var where = " ISNULL(p.Is_Del,0)=0 " + KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            if (f.PersonId.HasValue && f.PersonId.Value > 0) { where += " AND y.Person_ID=@pid"; p["@pid"] = f.PersonId.Value; }
            if (f.PersonIds != null && f.PersonIds.Count > 0) where += " AND y.Person_ID IN (" + string.Join(",", f.PersonIds.Where(x => x > 0).Distinct().Take(10000)) + ")";
            if (!string.IsNullOrWhiteSpace(f.Keyword)) { where += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw)"; p["@kw"] = "%" + f.Keyword.Trim() + "%"; }
            if (!string.IsNullOrWhiteSpace(f.ClassNo)) { where += " AND ISNULL(kp.Class_No,'')=@cls"; p["@cls"] = f.ClassNo.Trim(); }
            if (f.IncludeDisabled.HasValue && !f.IncludeDisabled.Value) where += " AND ISNULL(kp.Person_State,0)=0";
            var ex = (f.ExceptionType ?? "").Trim().ToLowerInvariant();
            if (f.OnlyAbnormal && ex.Length == 0) ex = "any";
            switch (ex)
            {
                case "late": where += " AND ISNULL(y.TotalLate_Minute,0)>0"; break;
                case "early": where += " AND ISNULL(y.TotalEarly_Minute,0)>0"; break;
                case "absent": where += " AND ISNULL(y.AbsentWork_Hour,0)>0"; break;
                case "overtime": where += " AND (ISNULL(y.Overtime_Hour,0)+ISNULL(y.Overrest_Hour,0)+ISNULL(y.Overholiday_Hour,0))>0"; break;
                case "leave": where += " AND ISNULL(y.TotalLeave_Hour,0)>0"; break;
                case "any": where += " AND (ISNULL(y.TotalLate_Minute,0)+ISNULL(y.TotalEarly_Minute,0)+ISNULL(y.AbsentWork_Hour,0)+ISNULL(y.TotalLeave_Hour,0))>0"; break;
            }
            return where;
        }

        private const string YearFrom = @" FROM dbo.KQ_Yearly y
 LEFT JOIN dbo.ST_Person p ON p.Person_ID=y.Person_ID
 LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID=p.Dept_ID
 LEFT JOIN dbo.KQ_Person kp ON kp.Person_ID=y.Person_ID
 LEFT JOIN dbo.KQ_Class c ON c.Class_No=kp.Class_No";

        private static Dictionary<string, object> MapYearItem(Dictionary<string, object> r)
        {
            var d = new Dictionary<string, object>
            {
                ["personId"] = Att.Int(r["Person_ID"]),
                ["personNo"] = Att.Trim(r["Person_No"]),
                ["personName"] = Att.Trim(r["Person_Name"]),
                ["deptId"] = Att.Int(r["Dept_ID"]),
                ["deptName"] = Att.Trim(r["Dept_Name"]),
                ["cardNo"] = Att.Trim(r["CardNo"]),
                ["classNo"] = Att.Trim(r["ClassNo"]),
                ["className"] = Att.Trim(r["ClassName"]),
                ["accountCode"] = Att.Trim(r["Y_Account"]),
                ["processed"] = true
            };
            foreach (var c in KqMonthlySchema.All())
            {
                if (c.Kind == "float") d[c.Key] = Math.Round(KqCommon.Dbl(r[c.Db]), 4);
                else d[c.Key] = (int)Math.Round(KqCommon.Dbl(r[c.Db]));
            }
            return d;
        }

        private static string BaseYearSelect(string where)
        {
            var mCols = string.Join(", ", KqMonthlySchema.All().Select(c => "y.[" + c.Db + "] AS [" + c.Db + "]"));
            return "SELECT y.ID_KEY, y.Person_ID, ISNULL(p.Person_No,'') AS Person_No, ISNULL(p.Person_Name,'') AS Person_Name, ISNULL(p.Dept_ID,0) AS Dept_ID, ISNULL(dp.Dept_Name,'') AS Dept_Name, ISNULL(p.Card_No,'') AS CardNo, ISNULL(kp.Class_No,'') AS ClassNo, ISNULL(c.Class_Name,'') AS ClassName, y.Account_Code AS Y_Account, " + mCols + YearFrom + " WHERE " + where;
        }

        private static object BuildYearMeta(SqlSession db, AttAccountCtx ctx, List<string> selected, List<Dictionary<string, object>> allAccRows)
        {
            var lastTotal = LastTotalInfo(db);
            List<string> lastAccounts = new List<string>();
            string lastTime = null; long? lastSnapshotId = null;
            if (lastTotal != null)
            {
                var t = lastTotal.GetType();
                lastAccounts = (List<string>)t.GetProperty("accounts").GetValue(lastTotal);
                lastTime = (string)t.GetProperty("time").GetValue(lastTotal);
                lastSnapshotId = (long)t.GetProperty("snapshotId").GetValue(lastTotal);
            }
            var lastSet = new HashSet<string>(lastAccounts ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var selSet = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
            var added = selected.Where(c => !lastSet.Contains(c)).ToList();
            var removed = (lastAccounts ?? new List<string>()).Where(c => !selSet.Contains(c)).ToList();
            var accountsChanged = lastTotal != null && (added.Count > 0 || removed.Count > 0);
            var untransferred = allAccRows.Where(r => selected.Contains(Att.Trim(r["Account_Code"])) && Att.Int(r["Account_Flag"]) != 1).Select(r => Att.Trim(r["Account_Code"])).ToList();

            var months = 0.0;
            foreach (var r in allAccRows)
            {
                if (!selected.Contains(Att.Trim(r["Account_Code"]))) continue;
                if (Att.IsDate(Att.Trim(r["Date_Bgn"]), out var b))
                {
                    var e = Att.IsDate(Att.Trim(r["Date_End"]), out var ee) ? ee : DateTime.Today;
                    months += Math.Max(1, Math.Round(((e - b).TotalDays + 1) / 30.4375, 1));
                }
            }

            var totalRows = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Yearly");
            var warnList = new List<string>();
            if (lastTotal == null) warnList.Add("尚未汇总年表（尚无汇总记录），当前年表数据为 0 行或历史遗留");
            if (accountsChanged) warnList.Add("账套集合已变化，年表需重新汇总（当前勾选与上次汇总不一致）");
            if (untransferred.Count > 0) warnList.Add("所选账套包含未结转账套（" + string.Join(",", untransferred) + "），其月报数据可能不完整");

            var colMeta = KqReportMonthly.ColumnMeta(db).Select(c => new { key = c.Key, dbColumn = c.Db, title = c.Title, group = c.Group, kind = c.Kind, editable = false }).ToList();
            return new
            {
                accountCode = ctx.AccountCode,
                accountName = ctx.AccountName,
                accountFlag = ctx.AccountFlag,
                source = "yearly",
                tableName = "KQ_Yearly",
                readOnly = true,
                accounts = selected,
                selectedCount = selected.Count,
                coverageMonths = Math.Round(months, 1),
                lastTotalInfo = lastTotal,
                lastTotalAccounts = lastAccounts,
                lastTotalTime = lastTime,
                lastTotalSnapshotId = lastSnapshotId,
                accountsChanged,
                addedAccounts = added,
                removedAccounts = removed,
                untransferredAccounts = untransferred,
                yearlyRows = totalRows,
                neverTotalled = lastTotal == null,
                runningJobId = RunningJobId(db, "YearTotal"),
                warning = warnList.Count > 0 ? string.Join("；", warnList) : null,
                warnings = warnList,
                columns = colMeta,
                schemaVersion = KqCommon.KqReportSchemaVersion,
                dataTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
        }

        public static AttResult List(string accountHeader, string userNo, KqFilterRequest f, bool accountsExplicit, int page, int pageSize)
        {
            page = page <= 0 ? 1 : page; pageSize = pageSize <= 0 ? 50 : (pageSize > 500 ? 500 : pageSize);
            f = f ?? new KqFilterRequest();
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932");
                if (err != null) return err;
                var selected = ResolveSelectedAccounts(db, f, accountsExplicit, out var aerr);
                if (aerr != null) return aerr;

                var baseSql = BaseYearSelect(BuildYearWhere(db, userNo, f, out var p));
                var sumCols = string.Join(", ", KqMonthlySchema.All().Select(c => "SUM(ISNULL([" + c.Db + "],0)) AS [" + c.Db + "]"));
                var agg = db.QueryRows("SELECT COUNT(1) AS totalRows, " + sumCols + " FROM (" + baseSql + ") b", p).FirstOrDefault() ?? new Dictionary<string, object>();
                var total = Att.Int(agg["totalRows"]);

                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var pageSql = "SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY b.Person_No, b.Person_ID) AS _rn, b.* FROM (" + baseSql + ") b) x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn";
                var items = db.QueryRows(pageSql, p).Select(MapYearItem).ToList();

                var summary = new Dictionary<string, object>();
                foreach (var c in KqMonthlySchema.All()) summary[c.Key] = c.Kind == "float" ? Math.Round(KqCommon.Dbl(agg[c.Db]), 2) : Att.Int(agg[c.Db]);
                summary["persons"] = total;
                summary["avgFactWork"] = total > 0 ? Math.Round(KqCommon.Dbl(agg["FactWork_Days"]) / total, 2) : 0;
                summary["avgFactWorkHour"] = total > 0 ? Math.Round(KqCommon.Dbl(agg["FactWork_Hour"]) / total, 2) : 0;
                var jSum = 0.0;
                for (var j = 101; j <= 118; j++) jSum += KqCommon.Dbl(agg["J" + j + "_Hour"]);
                summary["leaveHourDiff"] = Math.Round(KqCommon.Dbl(agg["TotalLeave_Hour"]) - jSum, 4);
                summary["leaveCheckOk"] = Math.Abs(KqCommon.Dbl(summary["leaveHourDiff"])) < 0.01;

                var allAccRows = db.QueryRows("SELECT Account_Code, Account_Flag, CONVERT(varchar(10),Date_Bgn,23) AS Date_Bgn, CONVERT(varchar(10),Date_End,23) AS Date_End FROM dbo.KQ_Account");
                return AttResult.Success(new { items, total, page, pageSize, summary, meta = BuildYearMeta(db, ctx, selected, allAccRows) });
            }
        }

        public static List<string[]> FetchExportRows(SqlSession db, AttAccountCtx ctx, string userNo, KqFilterRequest f, bool accountsExplicit, out List<string> headers, List<Dictionary<string, object>> rawDictOut = null)
        {
            f = f ?? new KqFilterRequest();
            var selected = ResolveSelectedAccounts(db, f, accountsExplicit, out var aerr);
            if (aerr != null) throw new InvalidOperationException(aerr.Message);
            var baseSql = BaseYearSelect(BuildYearWhere(db, userNo, f, out var p));
            var rows = db.QueryRows(baseSql + " ORDER BY ISNULL(dp.Dept_No,''), ISNULL(p.Person_No,''), y.Person_ID", p).Select(MapYearItem).ToList();
            if (rawDictOut != null) rawDictOut.AddRange(rows);

            var metaCols = KqReportMonthly.ColumnMeta(db);
            var allCols = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("personNo", "人员编号"), new KeyValuePair<string, string>("personName", "姓名"), new KeyValuePair<string, string>("deptName", "部门"), new KeyValuePair<string, string>("className", "班次") };
            allCols.AddRange(metaCols.Select(c => new KeyValuePair<string, string>(c.Key, c.Title)));
            var defKeys = new List<string> { "personNo", "personName", "deptName", "className", "mustWorkHour", "mustWorkDays", "factWorkHour", "factWorkDays", "absentWorkHour", "overtimeHour", "overrestHour", "overholidayHour", "totalLateMinute", "totalLateTimes", "totalEarlyMinute", "totalEarlyTimes", "totalLeaveHour", "totalLeaveDays" };
            var keys = KqReportDaily.ResolveColumnKeys(f.Columns, allCols.Select(x => x.Key).ToList(), defKeys);
            var titles = allCols.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            headers = keys.Select(k => titles[k]).ToList();
            return rows.Select(r => keys.Select(k =>
            {
                if (!r.TryGetValue(k, out var v) || v == null) return "0";
                var cd = KqMonthlySchema.All().FirstOrDefault(c => c.Key == k);
                if (cd != null && cd.Kind == "float") return KqCommon.FormatNum(KqCommon.Dbl(v), 2);
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            }).ToArray()).ToList();
        }

        /* ==================== 汇总来源拼接 ==================== */

        /// <summary>按账套标志给出月报来源子查询（含列名与 Account_Code 过滤），历史账套优先 History 表并兜底未搬迁到 History 的行。</summary>
        private static string AccountMonthlySourceSql(int accountFlag, string paramName, bool historyExists)
        {
            var cols = string.Join(",", KqMonthlySchema.All().Select(c => "s0.[" + c.Db + "]"));
            var mCols = string.Join(",", KqMonthlySchema.All().Select(c => "m.[" + c.Db + "]"));
            if (accountFlag == 0 || !historyExists)
                return "SELECT s0.Person_ID, " + cols + " FROM dbo.KQ_Monthly s0 WHERE s0.Account_Code=" + paramName;
            var hCols = string.Join(",", KqMonthlySchema.All().Select(c => "h.[" + c.Db + "]"));
            return "SELECT h.Person_ID, " + hCols + " FROM dbo.KQ_MonthlyHistory h WHERE h.Account_Code=" + paramName +
                   " UNION ALL SELECT m.Person_ID, " + mCols + " FROM dbo.KQ_Monthly m WHERE m.Account_Code=" + paramName +
                   " AND NOT EXISTS (SELECT 1 FROM dbo.KQ_MonthlyHistory h2 WHERE h2.Account_Code=" + paramName + ")";
        }

        private static List<Dictionary<string, object>> AccountRowsFor(SqlSession db, IEnumerable<string> selected)
        {
            var set = new HashSet<string>(selected ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            return db.QueryRows("SELECT Account_Code, Account_Name, CONVERT(varchar(10),Date_Bgn,23) AS Date_Bgn, CONVERT(varchar(10),Date_End,23) AS Date_End, Account_Flag FROM dbo.KQ_Account ORDER BY Account_Code")
                .Where(r => set.Contains(Att.Trim(r["Account_Code"]))).ToList();
        }

        private static object BuildSourceStats(SqlSession db, List<Dictionary<string, object>> accRows, string userNo, out int totalDistinctPersons)
        {
            var historyExists = Att.Int(db.Scalar("SELECT CASE WHEN OBJECT_ID('dbo.KQ_MonthlyHistory') IS NOT NULL THEN 1 ELSE 0 END")) == 1;
            var unions = new List<string>();
            var details = new List<object>();
            var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var untransferred = new List<string>();
            var i = 0;
            foreach (var r in accRows)
            {
                i++;
                var code = Att.Trim(r["Account_Code"]);
                var flag = Att.Int(r["Account_Flag"]);
                var pn = "@ac" + i.ToString(CultureInfo.InvariantCulture);
                p[pn] = code;
                var srcSql = AccountMonthlySourceSql(flag, pn, historyExists);
                var cnt = db.ScalarInt("SELECT COUNT(1) FROM (" + srcSql + ") x", new Dictionary<string, object> { [pn] = code });
                unions.Add(srcSql);
                details.Add(new { accountCode = code, accountName = Att.Trim(r["Account_Name"]), accountFlag = flag, flagText = Att.FlagText(flag), isTransferred = flag == 1, sourceRows = cnt, dateBgn = Att.Trim(r["Date_Bgn"]), dateEnd = Att.Trim(r["Date_End"]) });
                if (flag != 1) untransferred.Add(code);
            }
            totalDistinctPersons = 0;
            if (unions.Count == 0) return new { details, untransferredAccounts = untransferred, sourceRowsTotal = 0 };
            var unionSql = string.Join(" UNION ALL ", unions);
            var stats = db.QueryRows("SELECT COUNT(1) AS totalSrcRows, COUNT(DISTINCT s.Person_ID) AS distinctPersons FROM (" + unionSql + ") s WHERE EXISTS (SELECT 1 FROM dbo.KQ_Person kp WHERE kp.Person_ID=s.Person_ID)", p).FirstOrDefault();
            totalDistinctPersons = Att.Int(stats?["distinctPersons"]);
            return new
            {
                details,
                untransferredAccounts = untransferred,
                sourceRowsTotal = Att.Int(stats?["totalSrcRows"])
            };
        }

        /* ==================== 汇总预演与提交 ==================== */

        public static AttResult TotalPreview(string accountHeader, string userNo, KqYearTotalRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932");
                if (err != null) return err;
                var accounts = (req?.Accounts ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
                if (accounts.Count == 0) return KqCommon.Err(400, "40989", "账套集合为空：请至少勾选一个用于汇总的账套");
                var f = new KqFilterRequest { Accounts = accounts };
                var selected = ResolveSelectedAccounts(db, f, true, out var aerr);
                if (aerr != null) return aerr;

                var accRows = AccountRowsFor(db, selected);
                var statsObj = BuildSourceStats(db, accRows, userNo, out var affectedPersons);
                var statsType = statsObj.GetType();
                var details = statsType.GetProperty("details").GetValue(statsObj);
                var untransferred = (List<string>)statsType.GetProperty("untransferredAccounts").GetValue(statsObj);

                var lastTotal = LastTotalInfo(db);
                var lastAccounts = new List<string>();
                if (lastTotal != null) lastAccounts = (List<string>)lastTotal.GetType().GetProperty("accounts").GetValue(lastTotal);
                var lastSet = new HashSet<string>(lastAccounts, StringComparer.OrdinalIgnoreCase);
                var selSet = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
                var added = selected.Where(c => !lastSet.Contains(c)).ToList();
                var removed = lastAccounts.Where(c => !selSet.Contains(c)).ToList();

                var existingRows = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Yearly");
                var warnings = new List<string> { "年报汇总为全表重建（DELETE + INSERT），执行后将覆盖当前 KQ_Yearly 全部 " + existingRows + " 行，旧结果仅保留在自动生成的汇总前快照中" };
                if (untransferred.Count > 0) warnings.Add("所选账套包含未结转账套（" + string.Join(",", untransferred) + "），数据可能不完整");
                if (removed.Count > 0) warnings.Add("本次移除账套：" + string.Join(",", removed) + "，这些账套的数据将从新年表中消失");

                return AttResult.Success(new
                {
                    accounts = selected,
                    accountDetails = details,
                    accountCount = selected.Count,
                    lastTotalInfo = lastTotal,
                    lastTotalAccounts = lastAccounts,
                    addedAccounts = added,
                    removedAccounts = removed,
                    untransferredAccounts = untransferred,
                    affectedPersons,
                    willWriteRows = affectedPersons,
                    existingYearlyRows = existingRows,
                    willOverwriteRows = existingRows,
                    warnings,
                    runningJobId = RunningJobId(db, "YearTotal"),
                    monthlyRunningAccounts = RunningMonthlyAccounts(db, selected),
                    canSubmit = string.IsNullOrEmpty(RunningJobId(db, "YearTotal"))
                });
            }
        }

        private static List<string> RunningMonthlyAccounts(SqlSession db, List<string> selected)
        {
            var res = new List<string>();
            foreach (var r in db.QueryRows("SELECT DISTINCT Account_Code FROM dbo.BS_KqReportJob WHERE Job_Type='MonthlyCalc' AND Status IN (0,1)"))
            {
                var ac = Att.Trim(r["Account_Code"]);
                if (selected.Contains(ac)) res.Add(ac);
            }
            return res;
        }

        public static AttResult TotalCreate(string accountHeader, string userNo, KqYearTotalRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx, "40930", "40986");
                if (err != null) return err;
                if (req == null || !req.Confirm) return KqCommon.Err(400, "40003", "年表汇总将全表覆盖现有年表，请二次确认（confirm=true）后再提交");
                var accounts = (req.Accounts ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
                if (accounts.Count == 0) return KqCommon.Err(400, "40989", "账套集合为空：请至少勾选一个用于汇总的账套");
                var f = new KqFilterRequest { Accounts = accounts };
                var selected = ResolveSelectedAccounts(db, f, true, out var aerr);
                if (aerr != null) return aerr;

                try
                {
                    db.Begin();
                    var lockVal = db.Scalar("DECLARE @r int; EXEC @r=sp_getapplock @Resource='KQ.Monthly.AccountLock', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0; SELECT @r;");
                    if (lockVal == null || Att.Int(lockVal, -999) < 0)
                    {
                        db.Rollback();
                        return KqCommon.Err(409, "40988", "当前存在正在执行的月报修正/汇总事务，请稍后重试");
                    }
                    var runningY = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqReportJob WITH (UPDLOCK, HOLDLOCK) WHERE Job_Type='YearTotal' AND Status IN (0,1)");
                    if (runningY > 0) { db.Rollback(); return KqCommon.Err(409, "40988", "年表汇总正在进行中，请勿重复提交"); }
                    var runningM = RunningMonthlyAccounts(db, selected);
                    if (runningM.Count > 0) { db.Rollback(); return KqCommon.Err(409, "40988", "相关账套（" + string.Join(",", runningM) + "）正在生成月报，暂不能汇总年报"); }

                    var accountsJson = KqCommon.Json(selected);
                    if (accountsJson.Length > 900) { db.Rollback(); return KqCommon.Err(400, "40980", "所选账套数量过多，单次汇总请控制在合理范围内"); }
                    var paramJson = KqCommon.Json(new { accounts = selected });
                    var jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqReportJob(Job_Type, Report_Key, Account_Code, Param_Json, Status, Progress, Total, Operator, Create_Time)
OUTPUT INSERTED.Job_ID VALUES ('YearTotal', 'KqYearlyTotal', @ac, @pj, 0, 0, @tot, @op, GETDATE())",
                        SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@pj", paramJson), SqlSession.P("@tot", selected.Count), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50))));
                    db.Commit();
                    Att.Audit(db, userNo, "report", "year-total-create", "KQ_Yearly", jobId.ToString(CultureInfo.InvariantCulture), null, accountsJson, "提交年表汇总作业，账套集合：" + string.Join(",", selected));
                    return AttResult.Success(new { jobId = KqCommon.MakeJobId("rpt", jobId), status = 0, statusText = "排队中", accounts = selected, message = "年报汇总作业已提交，执行前将自动生成快照" });
                }
                catch (Exception ex)
                {
                    try { db.Rollback(); } catch { }
                    return KqCommon.Err(409, "40988", "创建年表汇总作业失败：" + ex.Message);
                }
            }
        }

        /* ==================== 后台汇总执行 ==================== */

        public static bool ProcessOneYearTotalJob()
        {
            long jobId = 0;
            using (var db = KqCommon.OpenDb())
            {
                db.Exec("UPDATE dbo.BS_KqReportJob SET Status=4, Error_Msg='年报汇总作业心跳超时，已标记失败（可能已回滚）', Finish_Time=GETDATE() WHERE Job_Type='YearTotal' AND Status=1 AND (Heartbeat_Time IS NULL OR Heartbeat_Time < DATEADD(minute,-30,GETDATE()))");
                db.Begin();
                try
                {
                    var r = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WITH (UPDLOCK, READPAST) WHERE Job_Type='YearTotal' AND Status=0 ORDER BY Job_ID").FirstOrDefault();
                    if (r == null) { db.Rollback(); return false; }
                    jobId = Convert.ToInt64(r["Job_ID"]);
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=1, Start_Time=ISNULL(Start_Time,GETDATE()), Heartbeat_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch { db.Rollback(); throw; }
            }
            RunYearTotalJob(jobId);
            return true;
        }

        private static void RunYearTotalJob(long jobId)
        {
            string userNo, currentAc; List<string> accounts;
            using (var db = KqCommon.OpenDb())
            {
                var r = db.QueryRows("SELECT * FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)).FirstOrDefault();
                if (r == null) return;
                userNo = Att.Trim(r["Operator"]); currentAc = Att.Trim(r["Account_Code"]);
                var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Param_Json"]), null);
                accounts = new List<string>();
                if (pj != null && pj.TryGetValue("accounts", out var av) && av != null)
                {
                    var json = av is System.Text.Json.JsonElement je ? je.GetRawText() : av.ToString();
                    accounts = KqCommon.JsonParse<List<string>>(json, new List<string>()) ?? new List<string>();
                }
            }

            Action<string> failJob = msg =>
            {
                using (var db2 = KqCommon.OpenDb())
                    db2.Exec("UPDATE dbo.BS_KqReportJob SET Status=4, Error_Msg=@m, Finish_Time=GETDATE() WHERE Job_ID=@id AND Status<>5", SqlSession.P("@m", KqCommon.TrimTo(msg, 1900)), SqlSession.P("@id", jobId));
            };

            if (accounts.Count == 0) { failJob("年报汇总账套集合为空，作业终止"); return; }

            long preSnapshotId = 0, postSnapshotId = 0;
            string postChecksum = null;
            var insertedRows = 0;

            using (var db = KqCommon.OpenDb())
            {
                try
                {
                    // 1. 执行前生成汇总前快照（KqYearly），保存现有 KQ_Yearly 全量数据
                    var preOk = KqReportExport.CreateYearlyTableSnapshot(db, YearlyReportType, currentAc, "[]", KqCommon.Json(new { beforeJobId = jobId, accounts }), "年表汇总前自动快照（jobId=" + jobId + "）", userNo, out preSnapshotId, out _, out var preErr);
                    if (!preOk) throw new InvalidOperationException("生成汇总前快照失败：" + preErr);

                    // 2. 单事务全表重建 KQ_Yearly
                    db.Begin();
                    try
                    {
                        var lockVal = db.Scalar("DECLARE @r int; EXEC @r=sp_getapplock @Resource='KQ.Monthly.AccountLock', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @r;");
                        if (lockVal == null || Att.Int(lockVal, -999) < 0)
                            throw new InvalidOperationException("40988：与正在执行的月报生成/修正互斥，年表汇总已取消（事务已回滚）");

                        var accRows = AccountRowsFor(db, accounts);
                        if (accRows.Count == 0) throw new InvalidOperationException("所选账套集合在数据库中不存在");

                        var historyExists = Att.Int(db.Scalar("SELECT CASE WHEN OBJECT_ID('dbo.KQ_MonthlyHistory') IS NOT NULL THEN 1 ELSE 0 END")) == 1;
                        var tempCols = string.Join(", ", KqMonthlySchema.All().Select(c => "[" + c.Db + "] float NULL"));
                        db.Exec("CREATE TABLE #ky_src (Person_ID int NOT NULL, " + tempCols + ")");

                        var stCols = string.Join(",", KqMonthlySchema.All().Select(c => c.Db));
                        var doneAcc = 0;
                        foreach (var ar in accRows)
                        {
                            var code = Att.Trim(ar["Account_Code"]);
                            var flag = Att.Int(ar["Account_Flag"]);
                            var srcSql = AccountMonthlySourceSql(flag, "@acCode", historyExists);
                            var insSql = "INSERT INTO #ky_src(Person_ID," + stCols + ") SELECT s.Person_ID," + stCols + " FROM (" + srcSql + ") s WHERE EXISTS (SELECT 1 FROM dbo.KQ_Person kp WHERE kp.Person_ID=s.Person_ID)";
                            db.Exec(insSql, SqlSession.P("@acCode", code));
                            doneAcc++;
                            db.Exec("UPDATE dbo.BS_KqReportJob SET Progress=@pg, Heartbeat_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@pg", doneAcc), SqlSession.P("@id", jobId));
                        }

                        // 汇总互斥再确认：若被外部置为取消则回滚
                        var stNow = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                        if (stNow == 5)
                        {
                            db.Rollback();
                            return;
                        }

                        db.Exec("DELETE FROM dbo.KQ_Yearly");
                        var sumList = KqMonthlySchema.All().Select(KqMonthlySchema.SumSelectExpr).ToList();
                        // SumSelectExpr 带 AS [列] 别名，在 INSERT SELECT 中合法
                        var insertSql = "INSERT INTO dbo.KQ_Yearly(Person_ID, " + stCols + ", Account_Code) SELECT s.Person_ID, " + string.Join(", ", sumList) + ", @firstAc FROM #ky_src s GROUP BY s.Person_ID";
                        db.Exec(insertSql, SqlSession.P("@firstAc", accounts[0]));
                        insertedRows = Att.Int(db.Scalar("SELECT COUNT(1) FROM dbo.KQ_Yearly"));

                        db.Exec("UPDATE dbo.BS_KqReportJob SET Progress=@pg, Row_Count=@rc, Heartbeat_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@pg", accRows.Count), SqlSession.P("@rc", insertedRows), SqlSession.P("@id", jobId));
                        db.Commit();
                    }
                    catch
                    {
                        try { db.Rollback(); } catch { }
                        throw;
                    }

                    // 3. 提交后生成结果快照（KqYearlyTotal），记录账套集合与校验和（“上次汇总信息”来源）
                    var postOk = KqReportExport.CreateYearlyTableSnapshot(db, YearTotalReportType, currentAc, KqCommon.Json(accounts), KqCommon.Json(new { jobId, accounts }), "年表汇总完成快照（jobId=" + jobId + "，账套 " + string.Join(",", accounts) + "）", userNo, out postSnapshotId, out postChecksum, out var postErr);
                    if (!postOk) throw new InvalidOperationException("年表已重建成功，但生成结果快照失败：" + postErr);

                    var detailJson = KqCommon.Json(new { preSnapshotId, snapshotId = postSnapshotId, checksum = postChecksum, accounts, rowCount = insertedRows, insertedCount = insertedRows, failedCount = 0 });
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=2, Progress=(SELECT Total FROM dbo.BS_KqReportJob WHERE Job_ID=@id), Row_Count=@rc, Detail_Json=@dj, Error_Msg=NULL, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id AND Status<>5",
                        SqlSession.P("@rc", insertedRows), SqlSession.P("@dj", detailJson), SqlSession.P("@id", jobId));
                    Att.Audit(db, userNo, "report", "year-total-done", "KQ_Yearly", jobId.ToString(CultureInfo.InvariantCulture), null, detailJson, "年表汇总完成：覆盖前快照 " + preSnapshotId + "，结果快照 " + postSnapshotId + "，共 " + insertedRows + " 人");

                    try { KqReportExport.CleanupSnapshots(db); } catch { }
                }
                catch (Exception ex)
                {
                    try { db.Rollback(); } catch { }
                    failJob(ex.Message);
                    try { Att.Audit(db, userNo, "report", "year-total-fail", "KQ_Yearly", jobId.ToString(CultureInfo.InvariantCulture), null, null, "年表汇总失败：" + ex.Message); } catch { }
                }
            }
        }
    }

    /// <summary>统计报表后台作业统一派发入口（月报生成 + 年表汇总）。不加跨调用非重入锁，避免被 AttendanceDataJobs 包裹时漏跑。</summary>
    public static class KqReportJobs
    {
        public static bool ProcessPendingJobs()
        {
            var worked = false;
            try { if (KqReportMonthly.ProcessOneMonthlyCalcJob()) worked = true; } catch { }
            try { if (KqReportYearly.ProcessOneYearTotalJob()) worked = true; } catch { }
            return worked;
        }
    }
}

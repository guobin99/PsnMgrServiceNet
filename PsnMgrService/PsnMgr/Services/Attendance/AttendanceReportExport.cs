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
    /// 统计报表统一导出与快照：≤ExportSyncLimit(默认5000) 同步 xlsx 文件流，超出（或指定 async）走 BS_KqReportJob 异步导出；
    /// 快照写 BS_KqReportSnapshot（元数据 + CSV 文件 + SHA256 校验和），保留 N 次/180 天，过期只删文件并置空 File_Path。
    /// </summary>
    public static class KqReportExport
    {
        private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        public static string NormalizeReportType(string raw)
        {
            switch ((raw ?? "").Trim().ToLowerInvariant())
            {
                case "kqdaily":
                case "daily":
                case "日报":
                    return "KqDaily";
                case "kqmonthly":
                case "monthly":
                case "month":
                    return "KqMonthly";
                case "kqyearly":
                case "yearly":
                case "year":
                    return "KqYearly";
                case "kqyearlytotal":
                    return "KqYearlyTotal";
                default:
                    return null;
            }
        }

        private static string ReportTypeName(string rt)
        {
            switch (rt)
            {
                case "KqDaily": return "考勤日报表";
                case "KqMonthly": return "考勤月报表";
                case "KqYearly": return "考勤年报表";
                default: return rt;
            }
        }

        private static AttAccountCtx LoadAccountCtx(SqlSession db, string accountCode)
        {
            var r = db.QueryRows("SELECT Account_Code, Account_Name, Account_Flag, CONVERT(varchar(10),Date_Bgn,23) AS Date_Bgn, CONVERT(varchar(10),Date_End,23) AS Date_End FROM dbo.KQ_Account WHERE Account_Code=@ac",
                SqlSession.P("@ac", accountCode)).FirstOrDefault();
            if (r == null) throw new InvalidOperationException("账套[" + accountCode + "]不存在");
            return new AttAccountCtx { AccountCode = accountCode, AccountName = Att.Trim(r["Account_Name"]), AccountFlag = Att.Int(r["Account_Flag"]), DateBgn = Att.Trim(r["Date_Bgn"]), DateEnd = Att.Trim(r["Date_End"]) };
        }

        private static List<string[]> FetchRows(SqlSession db, AttAccountCtx ctx, string userNo, string reportType, KqFilterRequest f, bool accountsExplicit, out List<string> headers, out List<string> canonicalLines, out string sheetName, out List<string> selectedAccounts)
        {
            f = f ?? new KqFilterRequest();
            selectedAccounts = new List<string>();
            canonicalLines = new List<string>();
            if (reportType == "KqDaily")
            {
                var raw = new List<Dictionary<string, object>>();
                var res = KqReportDaily.FetchExportRows(db, ctx, userNo, f, out headers, raw);
                sheetName = "考勤日报";
                var cols = KqReportDaily.Columns();
                foreach (var r in raw)
                {
                    var parts = new List<string> { Convert.ToString(r.TryGetValue("personNo", out var pn) ? pn : null, CultureInfo.InvariantCulture) ?? "", Convert.ToString(r.TryGetValue("worktimeDate", out var wd) ? wd : null, CultureInfo.InvariantCulture) ?? "" };
                    foreach (var c in cols)
                    {
                        if (c.Key == "personNo" || c.Key == "worktimeDate") continue;
                        parts.Add(Convert.ToString(r.TryGetValue(c.Key, out var v) ? v : null, CultureInfo.InvariantCulture) ?? "");
                    }
                    canonicalLines.Add(string.Join("|", parts));
                }
                return res;
            }
            if (reportType == "KqMonthly")
            {
                var raw = new List<Dictionary<string, object>>();
                var res = KqReportMonthly.FetchExportRows(db, ctx, userNo, f, out headers, out _, raw);
                sheetName = "考勤月报";
                foreach (var r in raw)
                    canonicalLines.Add(MonthlyCanonical(r));
                return res;
            }
            if (reportType == "KqYearly")
            {
                var raw = new List<Dictionary<string, object>>();
                var res = KqReportYearly.FetchExportRows(db, ctx, userNo, f, accountsExplicit, out headers, raw);
                sheetName = "考勤年报";
                foreach (var r in raw) canonicalLines.Add(MonthlyCanonical(r));
                selectedAccounts = (f.Accounts ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToList();
                if (selectedAccounts.Count == 0)
                    selectedAccounts = db.QueryRows("SELECT Account_Code FROM dbo.KQ_Account ORDER BY Account_Code").Select(x => Att.Trim(x["Account_Code"])).ToList();
                return res;
            }
            throw new InvalidOperationException("不支持的报表类型：" + reportType);
        }

        private static string MonthlyCanonical(Dictionary<string, object> r)
        {
            var parts = new List<string> { Convert.ToString(r.TryGetValue("personNo", out var pn) ? pn : null, CultureInfo.InvariantCulture) ?? "" };
            foreach (var c in KqMonthlySchema.All())
            {
                var v = r.TryGetValue(c.Key, out var val) ? val : null;
                if (v == null) parts.Add("");
                else if (c.Kind == "float") parts.Add(KqCommon.Dbl(v).ToString("0.####", CultureInfo.InvariantCulture));
                else parts.Add(Convert.ToString(v, CultureInfo.InvariantCulture));
            }
            return string.Join("|", parts);
        }

        /// <summary>供 KqJobs 异步 xlsx 导出作业调用：返回不含表头的数据行，表头经 out 返回。</summary>
        public static List<string[]> BuildRowsForExport(SqlSession db, string reportKey, string accountCode, string userNo, KqFilterRequest filter, out List<string> headers, out string sheetName)
        {
            var rt = NormalizeReportType(reportKey) ?? reportKey;
            var ctx = LoadAccountCtx(db, accountCode);
            return FetchRows(db, ctx, userNo, rt, filter ?? new KqFilterRequest(), filter?.Accounts != null, out headers, out _, out sheetName, out _);
        }

        public static AttResult Export(string accountHeader, string userNo, string reportTypeRaw, KqFilterRequest filter, bool accountsExplicit)
        {
            var reportType = NormalizeReportType(reportTypeRaw);
            if (reportType == "KqYearlyTotal") reportType = "KqYearly";
            if (reportType == null || reportType == "KqYearlyTotal") return KqCommon.Err(400, "40980", "导出报表类型无效（支持 daily/monthly/yearly）");
            filter = filter ?? new KqFilterRequest();

            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932");
                if (err != null) return err;

                List<string> headers; List<string> canonical; string sheetName; List<string> selectedAcc;
                List<string[]> rows;
                try
                {
                    rows = FetchRows(db, ctx, userNo, reportType, filter, accountsExplicit, out headers, out canonical, out sheetName, out selectedAcc);
                }
                catch (Exception ex)
                {
                    var msg = ex.Message ?? "导出查询失败";
                    if (msg.Contains("区间") || msg.Contains("月份") || msg.Contains("格式"))
                        return KqCommon.Err(400, "40980", msg);
                    throw;
                }

                var limit = KqCommon.ConfigInt(db, "Kq.Report.ExportSyncLimit", 5000);
                if (limit < 100) limit = 5000;
                var mode = (filter.ExportMode ?? filter.Format ?? "").Trim().ToLowerInvariant();

                if (mode == "sync" && rows.Count > limit)
                    return KqCommon.Err(409, "40982", "同步导出超过上限 " + limit + " 行（当前 " + rows.Count + " 行），请改用异步导出", new { rowCount = rows.Count, syncLimit = limit });

                var rangeLabel = RangeLabel(reportType, ctx, filter, selectedAcc);
                var baseName = ReportTypeName(reportType) + "_" + ctx.AccountCode + "_" + rangeLabel;

                if (mode == "async" || rows.Count > limit)
                {
                    var f2 = CloneFilter(filter, selectedAcc, reportType);
                    var r = KqJobs.CreateExport(accountHeader, userNo, reportType, f2, "xlsx", baseName);
                    return r;
                }

                try
                {
                    var sheet = new List<string[]> { headers.ToArray() };
                    sheet.AddRange(rows);
                    var bytes = CardXlsx.Build(sheetName, sheet, null);
                    var fileName = SanitizeFileName(baseName) + ".xlsx";
                    Att.Audit(db, userNo, "report", "export", reportType, ctx.AccountCode, null, KqCommon.Json(new { filter, rowCount = rows.Count }), "同步导出报表 " + fileName + "，共 " + rows.Count + " 行");
                    return AttResult.File(bytes, fileName, XlsxContentType);
                }
                catch (Exception ex)
                {
                    return KqCommon.Err(500, "40983", "生成导出文件失败：" + ex.Message);
                }
            }
        }

        private static KqFilterRequest CloneFilter(KqFilterRequest f, List<string> selectedAcc, string reportType)
        {
            // 异步导出通过 job 的 Account_Code 找账套；年表导出保留所选账套集合
            return new KqFilterRequest
            {
                DateBgn = f.DateBgn,
                DateEnd = f.DateEnd,
                Month = f.Month,
                DeptId = f.DeptId,
                DeptIds = f.DeptIds,
                PersonId = f.PersonId,
                PersonIds = f.PersonIds,
                CardNo = f.CardNo,
                Keyword = f.Keyword,
                MocNo = f.MocNo,
                DataFlags = f.DataFlags,
                FlagGroup = f.FlagGroup,
                ClassNo = f.ClassNo,
                ExceptionType = f.ExceptionType,
                OnlyAbnormal = f.OnlyAbnormal,
                OnlyIncomplete = f.OnlyIncomplete,
                OnlyUncalculated = f.OnlyUncalculated,
                IncludeDisabled = f.IncludeDisabled,
                IncludeUnprocessed = f.IncludeUnprocessed,
                ConfirmLargeRange = true,
                Accounts = reportType == "KqYearly" ? selectedAcc : f.Accounts,
                Columns = f.Columns,
                Format = "xlsx",
                ExportMode = "async"
            };
        }

        private static string RangeLabel(string reportType, AttAccountCtx ctx, KqFilterRequest f, List<string> selectedAcc)
        {
            if (reportType == "KqYearly")
            {
                var s = selectedAcc != null && selectedAcc.Count > 0 ? string.Join("+", selectedAcc.Take(3)) : "全部账套";
                if (selectedAcc != null && selectedAcc.Count > 3) s += "等" + selectedAcc.Count + "账套";
                return s;
            }
            if (reportType == "KqMonthly") return string.IsNullOrWhiteSpace(f.Month) ? (ctx.DateBgn + "~" + ctx.DateEnd) : f.Month;
            var b = string.IsNullOrWhiteSpace(f.DateBgn) ? ctx.DateBgn : f.DateBgn;
            var e = string.IsNullOrWhiteSpace(f.DateEnd) ? (ctx.DateEnd ?? DateTime.Today.ToString("yyyy-MM-dd")) : f.DateEnd;
            return b + "~" + e;
        }

        private static string SanitizeFileName(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var chars = (s ?? "export").ToCharArray();
            for (var i = 0; i < chars.Length; i++) if (bad.Contains(chars[i])) chars[i] = '_';
            return new string(chars);
        }

        /* ==================== 快照 ==================== */

        public static AttResult SnapshotCreate(string accountHeader, string userNo, string reportTypeRaw, KqFilterRequest filter, bool accountsExplicit)
        {
            var reportType = NormalizeReportType(reportTypeRaw);
            if (reportType == null || reportType == "KqYearlyTotal") return KqCommon.Err(400, "40980", "快照报表类型无效（支持 daily/monthly/yearly）");
            filter = filter ?? new KqFilterRequest();

            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932");
                if (err != null) return err;

                try
                {
                    List<string> headers; List<string> canonical; string sheetName; List<string> selectedAcc;
                    var rows = FetchRows(db, ctx, userNo, reportType, filter, accountsExplicit, out headers, out canonical, out sheetName, out selectedAcc);
                    var checksum = KqCommon.CheckSumRows(canonical);
                    var fileName = SanitizeFileName(ReportTypeName(reportType) + "_快照_" + ctx.AccountCode + "_" + DateTime.Now.ToString("yyyyMMddHHmmss")) + ".csv";
                    var savePath = Path.Combine(KqCommon.FileRoot(), "snapshot_" + reportType + "_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".csv");
                    File.WriteAllBytes(savePath, KqCommon.CsvBytes(headers, rows));

                    var accountsJson = reportType == "KqYearly" ? KqCommon.Json(selectedAcc) : "[]";
                    var condJson = KqCommon.Json(new { reportType, accountCode = ctx.AccountCode, filter, selectedAccounts = selectedAcc });
                    var remark = "区间/范围：" + RangeLabel(reportType, ctx, filter, selectedAcc);
                    var snapshotId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqReportSnapshot(Report_Type, Account_Code, Accounts_Json, Condition_Json, Schema_Version, Row_Count, Checksum, File_Name, File_Path, Operator, Create_Time, Remark)
OUTPUT INSERTED.Snapshot_ID VALUES (@rt, @ac, @aj, @cj, @sv, @rc, @ck, @fn, @fp, @op, GETDATE(), @rm)",
                        SqlSession.P("@rt", reportType), SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@aj", accountsJson),
                        SqlSession.P("@cj", condJson), SqlSession.P("@sv", KqCommon.KqReportSchemaVersion),
                        SqlSession.P("@rc", rows.Count), SqlSession.P("@ck", checksum), SqlSession.P("@fn", fileName),
                        SqlSession.P("@fp", savePath), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)), SqlSession.P("@rm", KqCommon.TrimTo(remark, 580))));

                    Att.Audit(db, userNo, "report", "snapshot", reportType, snapshotId.ToString(CultureInfo.InvariantCulture), null, checksum, "生成报表快照，行数 " + rows.Count + "，校验和 " + checksum.Substring(0, 16) + "…");
                    try { CleanupSnapshots(db); } catch { }

                    return AttResult.Success(new
                    {
                        snapshotId,
                        reportType,
                        reportTypeName = ReportTypeName(reportType),
                        rowCount = rows.Count,
                        checksum,
                        schemaVersion = KqCommon.KqReportSchemaVersion,
                        fileName,
                        downloadUrl = "/api/attendance/reports/snapshots/" + snapshotId.ToString(CultureInfo.InvariantCulture) + "/download",
                        message = "快照已生成"
                    });
                }
                catch (Exception ex)
                {
                    return KqCommon.Err(500, "40983", "快照生成失败：" + ex.Message);
                }
            }
        }

        /// <summary>年表汇总专用：对当前 KQ_Yearly 全表做结构化快照（含全部 78 数值列原始精度），用于覆盖前备份与“上次汇总信息”。</summary>
        public static bool CreateYearlyTableSnapshot(SqlSession db, string reportType, string accountCode, string accountsJson, string conditionJson, string remark, string userNo, out long snapshotId, out string checksum, out string errMsg)
        {
            snapshotId = 0; checksum = null; errMsg = null;
            try
            {
                if (accountsJson == null) accountsJson = "[]";
                if (accountsJson.Length > 980) accountsJson = accountsJson.Substring(0, 980);
                var headers = new List<string> { "Person_ID" };
                headers.AddRange(KqMonthlySchema.All().Select(c => c.Db));
                headers.Add("Account_Code");

                var rows = db.QueryRows("SELECT Person_ID, " + string.Join(",", KqMonthlySchema.All().Select(c => "[" + c.Db + "]")) + ", Account_Code FROM dbo.KQ_Yearly ORDER BY Person_ID");
                var csvRows = new List<string[]>();
                var canon = new List<string>();
                foreach (var r in rows)
                {
                    var vals = new List<string> { Convert.ToString(r["Person_ID"], CultureInfo.InvariantCulture) };
                    var canonParts = new List<string> { Convert.ToString(r["Person_ID"], CultureInfo.InvariantCulture) };
                    foreach (var c in KqMonthlySchema.All())
                    {
                        var v = r[c.Db];
                        if (v == null || v == DBNull.Value) { vals.Add("0"); canonParts.Add(""); }
                        else if (c.Kind == "float") { vals.Add(KqCommon.Dbl(v).ToString("0.######", CultureInfo.InvariantCulture)); canonParts.Add(vals[vals.Count - 1]); }
                        else { vals.Add(Convert.ToInt64(v).ToString(CultureInfo.InvariantCulture)); canonParts.Add(vals[vals.Count - 1]); }
                    }
                    vals.Add(Att.Trim(r["Account_Code"]));
                    canonParts.Add(Att.Trim(r["Account_Code"]));
                    csvRows.Add(vals.ToArray());
                    canon.Add(string.Join("|", canonParts));
                }
                checksum = KqCommon.CheckSumRows(canon);
                var fileName = (reportType == KqReportYearly.YearTotalReportType ? "年表汇总结果_" : "年表覆盖前快照_") + DateTime.Now.ToString("yyyyMMddHHmmss") + ".csv";
                var savePath = Path.Combine(KqCommon.FileRoot(), "yearly_snap_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".csv");
                File.WriteAllBytes(savePath, KqCommon.CsvBytes(headers, csvRows));

                snapshotId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqReportSnapshot(Report_Type, Account_Code, Accounts_Json, Condition_Json, Schema_Version, Row_Count, Checksum, File_Name, File_Path, Operator, Create_Time, Remark)
OUTPUT INSERTED.Snapshot_ID VALUES (@rt, @ac, @aj, @cj, @sv, @rc, @ck, @fn, @fp, @op, GETDATE(), @rm)",
                    SqlSession.P("@rt", KqCommon.TrimTo(reportType, 20)), SqlSession.P("@ac", KqCommon.TrimTo(accountCode, 20)), SqlSession.P("@aj", accountsJson),
                    SqlSession.P("@cj", conditionJson), SqlSession.P("@sv", KqCommon.KqReportSchemaVersion),
                    SqlSession.P("@rc", csvRows.Count), SqlSession.P("@ck", checksum), SqlSession.P("@fn", fileName),
                    SqlSession.P("@fp", savePath), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)), SqlSession.P("@rm", KqCommon.TrimTo(remark, 580))));
                return true;
            }
            catch (Exception ex)
            {
                errMsg = ex.Message;
                return false;
            }
        }

        public static void CleanupSnapshots(SqlSession db)
        {
            var keepDays = KqCommon.ConfigInt(db, "Kq.Report.SnapshotKeepDays", 180);
            var keepCount = KqCommon.ConfigInt(db, "Kq.Report.SnapshotKeep", 20);
            if (keepDays < 1) keepDays = 180;
            if (keepCount < 1) keepCount = 20;

            var all = db.QueryRows("SELECT Snapshot_ID, Report_Type, File_Path, Create_Time FROM dbo.BS_KqReportSnapshot WHERE File_Path IS NOT NULL ORDER BY Snapshot_ID DESC");
            var toClear = new List<long>();
            var root = KqCommon.FileRoot();
            foreach (var grp in all.GroupBy(r => Att.Trim(r["Report_Type"])))
            {
                var idx = 0;
                foreach (var r in grp)
                {
                    idx++;
                    var id = Convert.ToInt64(r["Snapshot_ID"]);
                    var fp = Att.Trim(r["File_Path"]);
                    var expiredByAge = r["Create_Time"] != DBNull.Value && Convert.ToDateTime(r["Create_Time"]) < DateTime.Now.AddDays(-keepDays);
                    var expiredByCount = idx > keepCount;
                    var fullOk = !string.IsNullOrWhiteSpace(fp) && fp.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(fp);
                    if (expiredByAge || expiredByCount || !fullOk)
                    {
                        if (fullOk) { try { File.Delete(fp); } catch { } }
                        toClear.Add(id);
                    }
                }
            }
            foreach (var chunk in ChunkList(toClear, 500))
            {
                if (chunk.Count == 0) continue;
                db.Exec("UPDATE dbo.BS_KqReportSnapshot SET File_Path=NULL WHERE Snapshot_ID IN (" + string.Join(",", chunk) + ")");
            }
        }

        private static IEnumerable<List<long>> ChunkList(List<long> src, int size)
        {
            for (var i = 0; i < src.Count; i += size) yield return src.Skip(i).Take(size).ToList();
        }

        public static AttResult Snapshots(string accountHeader, string reportTypeRaw, int page, int pageSize)
        {
            page = page <= 0 ? 1 : page; pageSize = pageSize <= 0 ? 50 : (pageSize > 500 ? 500 : pageSize);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx, "40930", "40932");
                if (err != null) return err;
                try { CleanupSnapshots(db); } catch { }

                var p = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                var where = " 1=1 ";
                var rt = NormalizeReportType(reportTypeRaw);
                if (!string.IsNullOrWhiteSpace(reportTypeRaw))
                {
                    if (rt == null) return KqCommon.Err(400, "40980", "快照类型无效");
                    where += " AND Report_Type=@rt"; p["@rt"] = rt;
                    if (rt == "KqDaily" || rt == "KqMonthly") { where += " AND Account_Code=@ac"; p["@ac"] = ctx.AccountCode; }
                }

                var keepDays = KqCommon.ConfigInt(db, "Kq.Report.SnapshotKeepDays", 180);
                if (keepDays < 1) keepDays = 180;
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqReportSnapshot WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var rows = db.QueryRows("SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY Snapshot_ID DESC) AS _rn, s.* FROM dbo.BS_KqReportSnapshot s WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p);

                var items = rows.Select(r =>
                {
                    var fp = Att.Trim(r["File_Path"]);
                    var exists = !string.IsNullOrWhiteSpace(fp) && File.Exists(fp);
                    var ct = r["Create_Time"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(r["Create_Time"]);
                    var byAge = ct.HasValue && ct.Value < DateTime.Now.AddDays(-keepDays);
                    var available = exists && !byAge;
                    var accounts = new List<string>();
                    var aj = Att.Trim(r["Accounts_Json"]);
                    if (aj.StartsWith("[")) accounts = KqCommon.JsonParse<List<string>>(aj, new List<string>()) ?? new List<string>();
                    var rtype = Att.Trim(r["Report_Type"]);
                    return new
                    {
                        snapshotId = Convert.ToInt64(r["Snapshot_ID"]),
                        reportType = rtype,
                        reportTypeName = rtype == "KqYearlyTotal" ? "年表汇总结果" : (rtype == KqReportYearly.YearlyReportType ? "年表覆盖前快照" : ReportTypeName(rtype)),
                        accountCode = Att.Trim(r["Account_Code"]),
                        accounts,
                        rowCount = Att.Int(r["Row_Count"]),
                        checksum = Att.Trim(r["Checksum"]),
                        schemaVersion = Att.Trim(r["Schema_Version"]),
                        fileName = Att.Trim(r["File_Name"]),
                        fileAvailable = available,
                        expired = !available,
                        statusText = available ? "可下载" : "已过期（仅保留元数据）",
                        downloadUrl = available ? "/api/attendance/reports/snapshots/" + Convert.ToInt64(r["Snapshot_ID"]).ToString(CultureInfo.InvariantCulture) + "/download" : null,
                        @operator = Att.Trim(r["Operator"]),
                        createTime = ct.HasValue ? ct.Value.ToString("yyyy-MM-dd HH:mm:ss") : "",
                        remark = Att.Trim(r["Remark"])
                    };
                }).ToList();

                return AttResult.Success(new { items, total, page, pageSize, keepDays, keepCount = KqCommon.ConfigInt(db, "Kq.Report.SnapshotKeep", 20) });
            }
        }

        public static AttResult SnapshotDownload(long snapshotId)
        {
            using (var db = KqCommon.OpenDb())
            {
                var r = db.QueryRows("SELECT File_Path, File_Name, Create_Time FROM dbo.BS_KqReportSnapshot WHERE Snapshot_ID=@id", SqlSession.P("@id", snapshotId)).FirstOrDefault();
                if (r == null) return KqCommon.Err(404, "40990", "快照不存在或已被清理（snapshotId=" + snapshotId + "）");
                var fp = Att.Trim(r["File_Path"]);
                var keepDays = KqCommon.ConfigInt(db, "Kq.Report.SnapshotKeepDays", 180);
                if (keepDays < 1) keepDays = 180;
                if (string.IsNullOrWhiteSpace(fp) || r["Create_Time"] == DBNull.Value || Convert.ToDateTime(r["Create_Time"]) < DateTime.Now.AddDays(-keepDays))
                    return KqCommon.Err(410, "40990", "快照文件已超过保留期限被清理，仅保留元数据（条件与校验和仍可核对）");
                var full = Path.GetFullPath(fp);
                if (!full.StartsWith(KqCommon.FileRoot(), StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                    return KqCommon.Err(410, "40990", "快照文件不存在或已被清理");
                return KqCommon.ReadFileResult(full, Att.Trim(r["File_Name"]), "text/csv;charset=utf-8");
            }
        }
    }
}

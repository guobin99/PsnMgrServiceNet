using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>三类作业表（dl / calc / rpt）统一查询、取消、文件下载与导出作业执行器。</summary>
    public static class KqJobs
    {
        public static AttResult GetJob(string jobId, string userNo)
        {
            if (!KqCommon.TryParseJobId(jobId, out var prefix, out var id))
                return KqCommon.Err(400, "41000", "jobId 格式无效");
            using (var db = KqCommon.OpenDb())
            {
                if (prefix == "dl" || prefix == "auto")
                {
                    var r = db.QueryRows("SELECT * FROM dbo.BS_KqDownloadJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                    if (r != null)
                    {
                        return AttResult.Success(KqDataImport.MapDownloadJob(r));
                    }
                    if (prefix == "dl") return KqCommon.Err(404, "41009", "作业不存在（jobId=" + jobId + "）");
                }
                if (prefix == "calc" || prefix == "auto")
                {
                    var r = db.QueryRows("SELECT * FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                    if (r != null) return AttResult.Success(KqDataDailyCalc.MapCalcJob(r));
                    if (prefix == "calc") return KqCommon.Err(404, "41009", "重算作业不存在（jobId=" + jobId + "）");
                }
                // rpt 或 auto
                var rr = db.QueryRows("SELECT * FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                if (rr != null) return AttResult.Success(MapReportJob(rr));
                return KqCommon.Err(404, "41009", "作业不存在或已被清理（jobId=" + jobId + "）");
            }
        }

        public static object MapReportJob(Dictionary<string, object> r)
        {
            var st = Att.Int(r["Status"]);
            var progress = Att.Int(r["Progress"]); var total = Att.Int(r["Total"]);
            var expireText = KqDataQuery.FormatDt(r["Expire_Time"]);
            var expired = st == 2 && !string.IsNullOrWhiteSpace(expireText) && DateTime.TryParse(expireText, out var exp) && exp < DateTime.Now;
            var hasFile = !string.IsNullOrWhiteSpace(Att.Trim(r["File_Path"])) && File.Exists(Att.Trim(r["File_Path"])) && !expired;
            var jid = KqCommon.MakeJobId("rpt", Convert.ToInt64(r["Job_ID"]));
            var detailObj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Detail_Json"]), null);
            return new
            {
                jobId = jid,
                numericId = Convert.ToInt64(r["Job_ID"]),
                kind = "report",
                jobType = Att.Trim(r["Job_Type"]),
                reportType = Att.Trim(r["Report_Key"]),
                reportKey = Att.Trim(r["Report_Key"]),
                accountCode = Att.Trim(r["Account_Code"]),
                status = st,
                statusText = expired ? "已过期" : KqCommon.JobStatusText(st),
                progress = progress,
                total = total,
                percent = total > 0 ? Math.Min(100, (int)Math.Round(progress * 100.0 / Math.Max(1, total))) : (st == 2 ? 100 : 0),
                rowCount = Att.Int(r["Row_Count"]),
                fileName = Att.Trim(r["File_Name"]),
                fileSize = Convert.ToInt64(r["File_Size"] == DBNull.Value ? 0 : (r["File_Size"] ?? 0)),
                downloadUrl = hasFile ? ("jobs/" + jid + "/download") : null,
                hasFile = hasFile,
                expired,
                errorMsg = Att.Trim(r["Error_Msg"]),
                detail = detailObj,
                message = st == 4 ? Att.Trim(r["Error_Msg"]) : (st == 5 ? "已取消" : (st == 3 ? "部分数据生成失败，详情见失败明细" : (expired ? "文件已过期，请重新导出" : null))),
                expireTime = expireText,
                @operator = Att.Trim(r["Operator"]),
                createTime = KqDataQuery.FormatDt(r["Create_Time"]),
                finishTime = KqDataQuery.FormatDt(r["Finish_Time"]),
                cancellable = st == 0 || st == 1
            };
        }

        public static AttResult CancelJob(string jobId, string userNo)
        {
            if (!KqCommon.TryParseJobId(jobId, out var prefix, out var id))
                return KqCommon.Err(400, "41000", "jobId 格式无效");
            using (var db = KqCommon.OpenDb())
            {
                var table = prefix == "dl" ? "BS_KqDownloadJob" : (prefix == "calc" ? "BS_KqCalcJob" : (prefix == "rpt" ? "BS_KqReportJob" : null));
                var stCol = "Status";
                if (table != null)
                {
                    var cur = db.QueryRows("SELECT Status FROM dbo." + table + " WHERE " + (table == "BS_KqReportJob" ? "Job_ID" : "Job_ID") + "=@id", SqlSession.P("@id", id)).FirstOrDefault();
                    if (cur == null) return KqCommon.Err(404, "41009", "作业不存在（jobId=" + jobId + "）");
                    var st = Att.Int(cur[stCol]);
                    if (st != 0 && st != 1) return KqCommon.Err(409, "41009", "作业已结束或已取消，不可取消（当前状态：" + KqCommon.JobStatusText(st) + "）");
                    db.Exec("UPDATE dbo." + table + " SET Status=5, Finish_Time=CASE WHEN Status=0 THEN GETDATE() ELSE Finish_Time END" + (table == "BS_KqCalcJob" ? ", Message='用户请求取消'" : "") + " WHERE Job_ID=@id", SqlSession.P("@id", id));
                    Att.Audit(db, userNo, "data", "job-cancel", table, id.ToString(CultureInfo.InvariantCulture), null, null, "取消作业 " + jobId);
                    return AttResult.Success(new { jobId = KqCommon.MakeJobId(table == "BS_KqDownloadJob" ? "dl" : (table == "BS_KqCalcJob" ? "calc" : "rpt"), id), status = 5, statusText = "已取消" }, "取消指令已下发，已提交分片/批次将保留");
                }

                // auto 按 dl -> calc -> rpt 顺序查找
                foreach (var pair in new[] { new[] { "BS_KqDownloadJob", "dl" }, new[] { "BS_KqCalcJob", "calc" }, new[] { "BS_KqReportJob", "rpt" } })
                {
                    var cur = db.Scalar("SELECT Status FROM dbo." + pair[0] + " WHERE Job_ID=@id", SqlSession.P("@id", id));
                    if (cur == null) continue;
                    var st = Att.Int(cur);
                    if (st != 0 && st != 1) return KqCommon.Err(409, "41009", "作业已结束或已取消，不可取消");
                    db.Exec("UPDATE dbo." + pair[0] + " SET Status=5, Finish_Time=CASE WHEN Status=0 THEN GETDATE() ELSE Finish_Time END" + (pair[0] == "BS_KqCalcJob" ? ", Message='用户请求取消'" : "") + " WHERE Job_ID=@id", SqlSession.P("@id", id));
                    Att.Audit(db, userNo, "data", "job-cancel", pair[0], id.ToString(CultureInfo.InvariantCulture), null, null, "取消作业");
                    return AttResult.Success(new { jobId = KqCommon.MakeJobId(pair[1], id), status = 5, statusText = "已取消" });
                }
                return KqCommon.Err(404, "41009", "作业不存在（jobId=" + jobId + "）");
            }
        }

        public static AttResult Download(string jobId)
        {
            if (!KqCommon.TryParseJobId(jobId, out var prefix, out var id))
                return KqCommon.Err(400, "41000", "jobId 格式无效");
            using (var db = KqCommon.OpenDb())
            {
                if (prefix == "dl")
                {
                    var r = db.QueryRows("SELECT Detail FROM dbo.BS_KqDownloadJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                    if (r == null) return KqCommon.Err(404, "41009", "作业不存在");
                    var det = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Detail"]), null);
                    var errFile = det != null && det.ContainsKey("errorFile") ? Att.Trim(det["errorFile"]) : "";
                    if (string.IsNullOrWhiteSpace(errFile)) return KqCommon.Err(404, "41009", "该作业没有错误明细文件");
                    return KqCommon.ReadFileResult(Path.Combine(KqCommon.FileRoot("errors"), Path.GetFileName(errFile)), "import_errors.csv", "text/csv;charset=utf-8");
                }
                if (prefix == "calc")
                {
                    var r = db.QueryRows("SELECT Param_Json FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                    if (r == null) return KqCommon.Err(404, "41009", "作业不存在");
                    var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Param_Json"]), null);
                    var lines = new List<string[]>();
                    if (pj != null && pj.TryGetValue("failedList", out var fl) && fl is System.Text.Json.JsonElement arr && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            string date = "", err = ""; int pc = 0, fp = 0;
                            if (item.TryGetProperty("date", out var dp)) date = dp.GetString();
                            if (item.TryGetProperty("error", out var ep)) err = ep.GetString();
                            if (item.TryGetProperty("personCount", out var pcn) && pcn.TryGetInt32(out var pcv)) pc = pcv;
                            if (item.TryGetProperty("firstPersonId", out var fpn) && fpn.TryGetInt32(out var fpv)) fp = fpv;
                            lines.Add(new[] { date, pc.ToString(), fp.ToString(), err });
                        }
                    }
                    var bytes = KqCommon.CsvBytes(new[] { "日期", "分片人数", "首个人员ID", "失败原因" }, lines);
                    return AttResult.File(bytes, "calc_failed_" + id.ToString(CultureInfo.InvariantCulture) + ".csv", "text/csv;charset=utf-8");
                }
                var rr = db.QueryRows("SELECT File_Path, File_Name, Status, Expire_Time FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", id)).FirstOrDefault();
                if (rr == null) return KqCommon.Err(404, "41009", "导出作业不存在");
                var st = Att.Int(rr["Status"]);
                if (st != 2) return KqCommon.Err(409, "41009", "导出文件尚未生成完成（当前状态：" + KqCommon.JobStatusText(st) + "）");
                var expStr = KqDataQuery.FormatDt(rr["Expire_Time"]);
                if (!string.IsNullOrWhiteSpace(expStr) && DateTime.TryParse(expStr, out var exp) && exp < DateTime.Now)
                    return KqCommon.Err(410, "40990", "导出文件已过期，请重新发起导出");
                var path = Att.Trim(rr["File_Path"]);
                var fname = Att.Trim(rr["File_Name"]);
                var ct = (fname ?? "").EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
                    ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                    : "text/csv;charset=utf-8";
                return KqCommon.ReadFileResult(path, fname, ct);
            }
        }

        /// <summary>创建异步导出作业到 BS_KqReportJob。</summary>
        public static AttResult CreateExport(string accountHeader, string userNo, string reportKey, KqFilterRequest filter, string format, string fileNamePrefix)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var running = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqReportJob WHERE Job_Type='Export' AND Status IN (0,1) AND Operator=@u", SqlSession.P("@u", userNo));
                if (running >= 10) return KqCommon.Err(429, "41015", "当前并发导出任务过多，请等待已有导出完成后再试");
                var paramJson = KqCommon.Json(new { filter = filter ?? new KqFilterRequest(), format = format ?? "csv", prefix = fileNamePrefix ?? reportKey });
                var expireHours = format == "xlsx" ? 24 * 7 : 24;
                long id = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqReportJob(Job_Type, Report_Key, Account_Code, Param_Json, Status, Progress, Total, Operator, Create_Time, Expire_Time)
OUTPUT INSERTED.Job_ID VALUES ('Export', @rk, @ac, @pj, 0, 0, 0, @op, GETDATE(), DATEADD(hour, @eh, GETDATE()))",
                    SqlSession.P("@rk", reportKey), SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@pj", paramJson),
                    SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)), SqlSession.P("@eh", expireHours)));
                Att.Audit(db, userNo, "data", "export", reportKey, id.ToString(CultureInfo.InvariantCulture), null, paramJson, "创建异步导出任务");
                return AttResult.Success(new { jobId = KqCommon.MakeJobId("rpt", id), status = 0, statusText = "排队中", async = true, expireHours, message = "导出任务已创建，完成后可下载" });
            }
        }

        public static bool ProcessOneExportJob()
        {
            long jobId = 0;
            using (var db = KqCommon.OpenDb())
            {
                db.Begin();
                try
                {
                    var r = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqReportJob WITH (UPDLOCK, READPAST) WHERE Job_Type='Export' AND Status=0 ORDER BY Job_ID").FirstOrDefault();
                    if (r == null) { db.Rollback(); return false; }
                    jobId = Convert.ToInt64(r["Job_ID"]);
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=1, Heartbeat_Time=GETDATE(), Start_Time=ISNULL(Start_Time,GETDATE()) WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch { db.Rollback(); throw; }
            }
            RunExportJob(jobId);
            return true;
        }

        private static void RunExportJob(long jobId)
        {
            using (var db = KqCommon.OpenDb())
            {
                try
                {
                    var r = db.QueryRows("SELECT * FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)).FirstOrDefault();
                    if (r == null || Att.Int(r["Status"]) == 5) return;
                    var reportKey = Att.Trim(r["Report_Key"]);
                    var accountCode = Att.Trim(r["Account_Code"]);
                    var userNo = Att.Trim(r["Operator"]);
                    var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Param_Json"]), new Dictionary<string, object>());
                    string format = pj != null && pj.ContainsKey("format") ? Att.Trim(pj["format"]) : "csv";
                    string prefix = pj != null && pj.ContainsKey("prefix") ? Att.Trim(pj["prefix"]) : reportKey;
                    var filter = new KqFilterRequest();
                    if (pj != null && pj.TryGetValue("filter", out var fobj) && fobj != null)
                    {
                        var fjson = fobj is System.Text.Json.JsonElement fe ? fe.GetRawText() : fobj.ToString();
                        filter = KqCommon.JsonParse<KqFilterRequest>(fjson, new KqFilterRequest()) ?? new KqFilterRequest();
                    }

                    byte[] fileBytes; string ext; long rowCount = 0;
                    if (format == "xlsx")
                    {
                        List<string> headers;
                        var rows = KqReportExport.BuildRowsForExport(db, reportKey, accountCode, userNo, filter, out headers, out var sheetName);
                        rowCount = rows.Count;
                        var sheet = new List<string[]> { headers.ToArray() };
                        sheet.AddRange(rows);
                        fileBytes = CardXlsx.Build(sheetName ?? "Sheet1", sheet, null);
                        ext = "xlsx";
                    }
                    else
                    {
                        var accRow = db.QueryRows("SELECT Account_Code, Account_Name, Account_Flag, CONVERT(varchar(10),Date_Bgn,23) Date_Bgn, CONVERT(varchar(10),Date_End,23) Date_End FROM dbo.KQ_Account WHERE Account_Code=@ac", SqlSession.P("@ac", accountCode)).FirstOrDefault();
                        if (accRow == null) throw new InvalidOperationException("导出账套不存在");
                        var ctx = new AttAccountCtx { AccountCode = accountCode, AccountName = Att.Trim(accRow["Account_Name"]), AccountFlag = Att.Int(accRow["Account_Flag"]), DateBgn = Att.Trim(accRow["Date_Bgn"]), DateEnd = Att.Trim(accRow["Date_End"]) };
                        List<string> headers;
                        List<string[]> rows;
                        if (reportKey == "KqRaw") rows = KqDataQuery.ExportRawRows(db, ctx, userNo, filter, out headers);
                        else if (reportKey == "KqInOut") rows = KqDataQuery.ExportInOutRows(db, ctx, userNo, filter, out headers);
                        else rows = KqDataQuery.ExportDailyRows(db, ctx, userNo, filter, reportKey == "KqHistory", out headers);
                        rowCount = rows.Count;
                        fileBytes = KqCommon.CsvBytes(headers, rows);
                        ext = "csv";
                    }

                    var stCheck = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqReportJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                    if (stCheck == 5) return;

                    var fileName = SanitizeFileName(prefix) + "_" + accountCode + "_" + DateTime.Now.ToString("yyyyMMddHHmmss") + "." + ext;
                    var savePath = Path.Combine(KqCommon.FileRoot(), "export_" + jobId.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + "." + ext);
                    File.WriteAllBytes(savePath, fileBytes);
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=2, Progress=100, Total=CASE WHEN Total>0 THEN Total ELSE @pg END, File_Name=@fn, File_Path=@fp, File_Size=@fs, Row_Count=@rc, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id AND Status<>5",
                        SqlSession.P("@fn", fileName), SqlSession.P("@fp", savePath), SqlSession.P("@fs", fileBytes.Length), SqlSession.P("@rc", rowCount), SqlSession.P("@pg", rowCount), SqlSession.P("@id", jobId));
                    Att.Audit(db, userNo, "data", "export-done", reportKey, jobId.ToString(CultureInfo.InvariantCulture), null, fileName, "异步导出完成：行数 " + rowCount + "，大小 " + fileBytes.Length + " 字节");
                }
                catch (Exception ex)
                {
                    db.Exec("UPDATE dbo.BS_KqReportJob SET Status=4, Error_Msg=@m, Finish_Time=GETDATE() WHERE Job_ID=@id AND Status<>5",
                        SqlSession.P("@m", KqCommon.TrimTo(ex.Message, 1900)), SqlSession.P("@id", jobId));
                }
            }
        }

        private static string SanitizeFileName(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var chars = (s ?? "export").ToCharArray();
            for (var i = 0; i < chars.Length; i++) if (bad.Contains(chars[i])) chars[i] = '_';
            return new string(chars);
        }
    }

    /// <summary>考勤数据作业轮询入口（接入 AttendanceJobWorker 与 AttendanceJobTimer）。</summary>
    public static class AttendanceDataJobs
    {
        private static int _inside;

        public static bool ProcessPendingJobs()
        {
            // 单进程内防止重入导致同一作业重复执行
            if (System.Threading.Interlocked.CompareExchange(ref _inside, 1, 0) != 0) return false;
            try
            {
                var worked = false;
                try { if (KqDataImport.ProcessOneFileImportJob()) worked = true; } catch { }
                try { if (KqDataDailyCalc.ProcessOneCalcJob()) worked = true; } catch { }
                try { if (KqJobs.ProcessOneExportJob()) worked = true; } catch { }
                try { if (KqReportJobs.ProcessPendingJobs()) worked = true; } catch { }
                return worked;
            }
            finally { System.Threading.Interlocked.Exchange(ref _inside, 0); }
        }
    }
}

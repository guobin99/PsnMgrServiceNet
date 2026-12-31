using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Net.Sockets;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>考勤数据导入与整理：服务端状态只读回执、CSV/TXT 文件解析与异步入库、按日事务重建。</summary>
    public static class KqDataImport
    {
        public class ImportRow
        {
            public int LineNo { get; set; }
            public string CardNo { get; set; }
            public string BrushDate { get; set; }
            public string BrushTime { get; set; }
            public string MocNo { get; set; }
            public int DataFlag { get; set; }
            public DateTime BrushDateTime { get; set; }
            public int? PersonId { get; set; }
            public string RawLine { get; set; }
        }

        public class ParsedImport
        {
            public List<ImportRow> Valid { get; set; } = new List<ImportRow>();
            public List<object> Errors { get; set; } = new List<object>();
            public List<string> BadRawLines { get; set; } = new List<string>();
            public int TotalLines { get; set; }
            public bool FormatFatal { get; set; }
            public string FatalReason { get; set; }
        }

        public static MocServiceAddress ResolveService(SqlSession db, out string error)
        {
            error = null;
            try { return MocService.Resolve(db, null, out error); }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        public static bool ProbeTcp(string host, int port, int timeoutMs, out string message)
        {
            message = null;
            try
            {
                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        try { client.Close(); } catch { }
                        message = "连接超时";
                        return false;
                    }
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        public static AttResult ServiceStatus(string accountHeader)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var addr = ResolveService(db, out var resolveErr);
                var available = false; var probeMsg = resolveErr;
                if (addr != null && !string.IsNullOrWhiteSpace(addr.host))
                    available = ProbeTcp(addr.host, addr.port, 800, out probeMsg);
                else if (string.IsNullOrWhiteSpace(probeMsg)) probeMsg = "未配置 ConsumeAndSvr 服务地址";

                var serverInfo = db.QueryRows(@"SELECT MAX(CONVERT(varchar(19), Brush_DateTime, 120)) AS MaxDt,
 MAX(Brush_Date) AS MaxDate, COUNT(1) AS TotalRows,
 SUM(CASE WHEN Brush_DateTime >= DATEADD(hour, -24, GETDATE()) THEN 1 ELSE 0 END) AS Rows24h
 FROM dbo.KQ_Download" + KqCommon.Suffix(ctx) + " WHERE ISNULL(FileName,'')=''").FirstOrDefault();
                var lastDeal = db.QueryRows("SELECT TOP 1 Finish_Time, Operator, Date_Bgn, Date_End, Written_Rows, Deleted_Rows FROM dbo.BS_KqDownloadJob WHERE Mode='deal' AND Status IN (2,3) ORDER BY Job_ID DESC").FirstOrDefault();
                var maxServerDt = Att.Trim(serverInfo["MaxDt"]);
                DateTime parsedMax;
                var stale24h = true;
                if (DateTime.TryParse(maxServerDt, out parsedMax)) stale24h = (DateTime.Now - parsedMax).TotalHours > 24;
                var maxDownloadAny = db.Scalar("SELECT MAX(Brush_Date) FROM dbo.KQ_Download" + KqCommon.Suffix(ctx));

                object dealInfo = lastDeal == null ? null : new
                {
                    finishTime = KqDataQuery.FormatDt(lastDeal["Finish_Time"]),
                    @operator = Att.Trim(lastDeal["Operator"]),
                    dateBgn = Att.Trim(lastDeal["Date_Bgn"]),
                    dateEnd = Att.Trim(lastDeal["Date_End"]),
                    writtenRows = Att.Int(lastDeal["Written_Rows"]),
                    deletedRows = Att.Int(lastDeal["Deleted_Rows"])
                };
                var outIn = KqCommon.ParamInt(db, "KQ_OutIn", 61);
                var outLeave = KqCommon.ParamInt(db, "KQ_OutLeave", 31);
                return AttResult.Success(new
                {
                    service = new
                    {
                        host = addr != null ? addr.host : "",
                        port = addr != null ? addr.port : 0,
                        source = addr != null ? addr.source : "",
                        address = addr != null ? (addr.host + ":" + addr.port) : "",
                        available,
                        message = available ? "ConsumeAndSvr 通讯端口可达" : ("服务端不可用：" + (probeMsg ?? resolveErr ?? "无法连接"))
                    },
                    serverImport = new
                    {
                        lastBrushDateTime = maxServerDt,
                        lastBrushDate = Att.Trim(serverInfo["MaxDate"]),
                        totalRows = Att.Int(serverInfo["TotalRows"]),
                        rows24h = Att.Int(serverInfo["Rows24h"]),
                        stale24h,
                        warning = stale24h ? "最近 24 小时无新记录，请检查 5501 服务端（或使用文件导入补数）" : null
                    },
                    lastDeal = dealInfo,
                    lastRawDate = Att.Trim(maxDownloadAny),
                    thresholds = new { kqOutIn = outIn, kqOutLeave = outLeave },
                    notice = "采集由 5501 消费服务端负责；本页仅提供文件导入与整理。导入后不会自动整理。"
                });
            }
        }

        private static bool LooksLikeHeader(List<string> row)
        {
            if (row == null || row.Count < 3) return false;
            var c0 = (row[0] ?? "").Trim(); var c1 = (row[1] ?? "").Trim();
            if (c0.IndexOf('卡') >= 0 || c1.IndexOf('日') >= 0) return true;
            if (c0.StartsWith("card", StringComparison.OrdinalIgnoreCase) || c1.StartsWith("date", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static Dictionary<string, int> LoadCardPersonMap(SqlSession db)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rows = db.QueryRows("SELECT Person_ID, Card_No FROM dbo.ST_Person WHERE ISNULL(Card_No,'')<>'' ORDER BY CASE WHEN ISNULL(Is_Del,0)=0 THEN 0 ELSE 1 END, Person_ID");
            foreach (var r in rows)
            {
                var card = Att.Trim(r["Card_No"]);
                if (card.Length > 0 && !map.ContainsKey(card)) map[card] = Att.Int(r["Person_ID"]);
            }
            return map;
        }

        public static ParsedImport ParseImportText(SqlSession db, string content, string defaultFileName, bool validateAccountRange, string accBgn, string accEnd, KqImportFormat.FormatConfig format = null)
        {
            if (format != null && !string.Equals(format.Mode, "standard", StringComparison.OrdinalIgnoreCase))
                return KqImportFormat.ParseCustom(db, content, format, validateAccountRange, accBgn, accEnd);
            var result = new ParsedImport();
            if (string.IsNullOrWhiteSpace(content))
            {
                result.FormatFatal = true; result.FatalReason = "导入内容为空";
                return result;
            }
            var rows = KqCommon.ParseDelimited(content);
            if (rows.Count == 0)
            {
                result.FormatFatal = true; result.FatalReason = "未解析到任何数据行";
                return result;
            }
            var startIndex = 0;
            if (LooksLikeHeader(rows[0])) startIndex = 1;
            else
            {
                // 首行非表头，但列数 <4 视为列结构错误
                if (rows[0].Count < 4)
                {
                    result.FormatFatal = true;
                    result.FatalReason = "导入文件列缺失：须为 卡号,日期,时刻,机号[,数据类型]";
                    return result;
                }
            }

            var cardMap = LoadCardPersonMap(db);
            DateTime minDt = DateTime.MaxValue, maxDt = DateTime.MinValue;
            for (var i = startIndex; i < rows.Count; i++)
            {
                var lineNo = i + 1;
                var r = rows[i];
                result.TotalLines++;
                var raw = string.Join(",", r);
                string errMsg = null;
                string card = r.Count > 0 ? (r[0] ?? "").Trim() : "";
                string date = r.Count > 1 ? (r[1] ?? "").Trim() : "";
                string time = r.Count > 2 ? (r[2] ?? "").Trim() : "";
                string moc = r.Count > 3 ? (r[3] ?? "").Trim() : "";
                var flag = 0;

                if (r.Count < 4) errMsg = "列数不足（至少 4 列：卡号,日期,时刻,机号）";
                else if (card.Length == 0 || card.Length > 12) errMsg = "卡号为空或超过 12 位";
                else if (!Att.IsDate(date, out var dt)) errMsg = "日期格式非法，须为 yyyy-MM-dd";
                else if (!KqCommon.IsStrictHm(time)) errMsg = "时刻格式非法，须为 HH:mm（00:00–23:59）";
                else if (moc.Length == 0 || moc.Length > 3) errMsg = "机号为空或超过 3 位";
                else if (r.Count >= 5 && (r[4] ?? "").Trim().Length > 0)
                {
                    if (!int.TryParse(r[4].Trim(), out flag) || flag < 0 || flag > 32767)
                    { errMsg = "数据类型(Data_Flag)非法"; flag = 0; }
                }
                else flag = 0;

                if (errMsg == null && validateAccountRange)
                {
                    if (!string.IsNullOrWhiteSpace(accBgn) && string.CompareOrdinal(date, accBgn) < 0) errMsg = "日期超出当前账套开始日期(" + accBgn + ")";
                    else if (!string.IsNullOrWhiteSpace(accEnd) && string.CompareOrdinal(date, accEnd) > 0) errMsg = "日期超出当前账套结束日期(" + accEnd + ")";
                }

                if (errMsg != null)
                {
                    result.Errors.Add(new { lineNo, reason = errMsg, raw });
                    result.BadRawLines.Add(lineNo + ": " + raw);
                    continue;
                }
                DateTime.TryParseExact(date + " " + time, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var bdt);
                if (bdt < minDt) minDt = bdt;
                if (bdt > maxDt) maxDt = bdt;
                int? pid = cardMap.TryGetValue(card, out var found) ? (int?)found : null;
                result.Valid.Add(new ImportRow
                {
                    LineNo = lineNo,
                    CardNo = card,
                    BrushDate = date,
                    BrushTime = time,
                    MocNo = moc,
                    DataFlag = flag,
                    BrushDateTime = bdt,
                    PersonId = pid,
                    RawLine = raw
                });
            }
            return result;
        }

        public static AttResult Import(string accountHeader, string userNo, string fileName, byte[] fileBytes, string contentText, bool preview, string formatJson = null)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                string content = fileBytes != null && fileBytes.Length > 0 ? KqCommon.DecodeText(fileBytes) : (contentText ?? "");
                if (string.IsNullOrWhiteSpace(content))
                    return KqCommon.Err(400, "41007", "未收到导入文件内容（请上传 csv/txt 文件）");
                string fmtErr;
                var fmt = KqImportFormat.ResolveForRequest(db, formatJson, out fmtErr);
                if (fmt == null) return KqCommon.Err(400, "41007", "导入格式配置无效：" + fmtErr);
                var parsed = ParseImportText(db, content, fileName, true, ctx.DateBgn, ctx.DateEnd, fmt);
                if (parsed.FormatFatal)
                    return KqCommon.Err(400, "41007", "导入文件格式错误：" + parsed.FatalReason, new { errors = new[] { new { lineNo = 0, reason = parsed.FatalReason } } });

                var distinctInFile = parsed.Valid.Select(v => new { Key = ((v.PersonId.HasValue && v.PersonId.Value > 0) ? "P" + v.PersonId : "C" + v.CardNo) + "|" + v.BrushDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), v.BrushDate }).GroupBy(x => x.Key).Count();
                var dupInFile = parsed.Valid.Count - distinctInFile;
                var minDate = parsed.Valid.Count > 0 ? parsed.Valid.Min(v => v.BrushDate) : null;
                var maxDate = parsed.Valid.Count > 0 ? parsed.Valid.Max(v => v.BrushDate) : null;

                if (preview)
                {
                    return AttResult.Success(new
                    {
                        preview = true,
                        fileName = fileName ?? "导入内容",
                        totalLines = parsed.TotalLines,
                        validCount = parsed.Valid.Count,
                        badCount = parsed.Errors.Count,
                        rowBad = parsed.Errors.Count,
                        dupInFile,
                        minDate,
                        maxDate,
                        formatMode = fmt.Mode,
                        formatSummary = KqImportFormat.Summary(fmt),
                        firstRows = parsed.Valid.Take(20).Select(v => new
                        {
                            lineNo = v.LineNo, cardNo = v.CardNo, brushDate = v.BrushDate, brushTime = v.BrushTime,
                            mocNo = v.MocNo, dataFlag = v.DataFlag, personId = v.PersonId, raw = v.RawLine
                        }).ToList(),
                        errors = parsed.Errors.Take(200).ToList(),
                        hint = "预览确认后正式导入；导入完成后不会自动整理，请按需执行整理。"
                    });
                }

                if (parsed.Valid.Count == 0 && parsed.Errors.Count > 0)
                {
                    var errFile = SaveErrorCsv(parsed);
                    return KqCommon.Err(400, "41007", "导入文件无有效行（格式错误 " + parsed.Errors.Count + " 行）", new
                    {
                        rowBad = parsed.Errors.Count,
                        rowInserted = 0,
                        rowDup = 0,
                        errors = parsed.Errors.Take(200).ToList(),
                        errorFile = errFile != null ? Path.GetFileName(errFile) : null
                    });
                }

                // 写入临时文件，交给后台作业解析入库（支持进程内队列/重启轮询，文件导入不入库重复）
                var upDir = KqCommon.FileRoot("kq-uploads");
                var tempPath = Path.Combine(upDir, "imp_" + Guid.NewGuid().ToString("N") + ".csv");
                File.WriteAllText(tempPath, content, new UTF8Encoding(false));

                long jobId;
                using (var insertDb = KqCommon.OpenDb())
                {
                    var idObj = insertDb.Scalar(@"INSERT INTO dbo.BS_KqDownloadJob(Account_Code, Mode, Source_File, Status, Progress, Total, Row_Inserted, Row_Dup, Row_Bad, Operator, Create_Time, Detail)
OUTPUT INSERTED.Job_ID VALUES (@ac, 'file', @sf, 0, 0, @tot, 0, 0, @bad, @op, GETDATE(), @dt)",
                        SqlSession.P("@ac", ctx.AccountCode),
                        SqlSession.P("@sf", KqCommon.TrimTo(fileName ?? "import.csv", 200)),
                        SqlSession.P("@tot", parsed.TotalLines),
                        SqlSession.P("@bad", parsed.Errors.Count),
                        SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)),
                        SqlSession.P("@dt", KqCommon.Json(new { tempFile = tempPath, minDate, maxDate, format = fmt })));
                    jobId = Att.Int(idObj);
                }
                Att.Audit(db, userNo, "data", "import", "BS_KqDownloadJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                    KqCommon.Json(new { fileName, total = parsed.TotalLines, valid = parsed.Valid.Count, bad = parsed.Errors.Count }), "创建文件导入作业");
                return AttResult.Success(new
                {
                    jobId = KqCommon.MakeJobId("dl", jobId),
                    numericId = jobId,
                    status = 0,
                    statusText = "排队中",
                    total = parsed.TotalLines,
                    validCount = parsed.Valid.Count,
                    rowBad = parsed.Errors.Count,
                    message = "导入作业已创建，正在后台入库"
                });
            }
        }

        private static string SaveErrorCsv(ParsedImport parsed)
        {
            try
            {
                var path = Path.Combine(KqCommon.FileRoot("errors"), "importerr_" + DateTime.Now.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".csv");
                File.WriteAllBytes(path, KqCommon.CsvBytes(new[] { "行号与原因" }, parsed.BadRawLines.Select(x => new[] { x }).ToList()));
                return path;
            }
            catch { return null; }
        }

        /* ==================== 后台文件导入执行 ==================== */

        public static bool ProcessOneFileImportJob()
        {
            long jobId = 0;
            using (var db = KqCommon.OpenDb())
            {
                db.Begin();
                try
                {
                    var row = db.QueryRows(@"SELECT TOP 1 Job_ID, Account_Code, Source_File, Detail FROM dbo.BS_KqDownloadJob WITH (UPDLOCK, READPAST)
 WHERE Mode='file' AND Status=0 ORDER BY Job_ID").FirstOrDefault();
                    if (row == null) { db.Rollback(); return false; }
                    jobId = long.Parse(Att.Str(row["Job_ID"]), CultureInfo.InvariantCulture);
                    db.Exec("UPDATE dbo.BS_KqDownloadJob SET Status=1, Heartbeat_Time=GETDATE() WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch { db.Rollback(); throw; }
            }
            RunFileImportJob(jobId);
            return true;
        }

        private static void RunFileImportJob(long jobId)
        {
            string tempFile = null;
            using (var db = KqCommon.OpenDb())
            {
                try
                {
                    var job = db.QueryRows("SELECT Job_ID, Account_Code, Source_File, Row_Bad, Detail FROM dbo.BS_KqDownloadJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)).FirstOrDefault();
                    if (job == null) return;
                    var detail = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(job["Detail"]), new Dictionary<string, object>());
                    tempFile = detail != null && detail.ContainsKey("tempFile") ? Att.Trim(detail["tempFile"]) : null;
                    if (string.IsNullOrWhiteSpace(tempFile) || !File.Exists(tempFile))
                        throw new InvalidOperationException("导入临时文件不存在或已被清理");
                    var bytes = File.ReadAllBytes(tempFile);
                    var content = KqCommon.DecodeText(bytes);
                    var jobFormat = KqImportFormat.FromJobDetail(detail, db);
                    var parsed = ParseImportText(db, content, Att.Trim(job["Source_File"]), false, null, null, jobFormat);
                    var cardMap = LoadCardPersonMap(db);

                    long inserted = 0; long processed = 0;
                    var totalValid = parsed.Valid.Count;
                    var cancelled = false;
                    int batchSize = KqCommon.ConfigInt(db, "Kq.Data.ImportBatchSize", 2000);
                    if (batchSize < 100) batchSize = 100; if (batchSize > 5000) batchSize = 5000;

                    db.Exec("CREATE TABLE #imp(Person_ID int NULL, Card_No varchar(12), Brush_Date varchar(10), Brush_Time varchar(5), Moc_No varchar(3), Data_Flag smallint, Brush_DateTime datetime)");

                    for (var offset = 0; offset < totalValid; offset += batchSize)
                    {
                        var curStatus = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqDownloadJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                        if (curStatus == 5) { cancelled = true; break; }
                        db.Exec("DELETE FROM #imp");
                        var slice = parsed.Valid.Skip(offset).Take(batchSize).ToList();
                        var values = new List<string>(slice.Count);
                        foreach (var v in slice)
                        {
                            if (!cardMap.TryGetValue(v.CardNo, out var pid)) pid = v.PersonId ?? 0;
                            var pExpr = pid > 0 ? pid.ToString(CultureInfo.InvariantCulture) : "NULL";
                            values.Add("(" + pExpr + ",'" + EscSql(v.CardNo) + "','" + v.BrushDate + "','" + v.BrushTime + "','" + EscSql(v.MocNo) + "'," + v.DataFlag.ToString(CultureInfo.InvariantCulture) + ",'" + v.BrushDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "')");
                        }
                        // 每 500 行一组 INSERT，避免单语句过大
                        for (var vOff = 0; vOff < values.Count; vOff += 500)
                        {
                            db.Exec("INSERT INTO #imp(Person_ID, Card_No, Brush_Date, Brush_Time, Moc_No, Data_Flag, Brush_DateTime) VALUES " + string.Join(",", values.Skip(vOff).Take(500)));
                        }
                        var srcName = KqCommon.TrimTo(Att.Trim(job["Source_File"]), 128);
                        var n = db.Exec(@"INSERT INTO dbo.KQ_Download(Person_ID, Card_No, Brush_Date, Brush_Time, Moc_No, Data_Flag, Brush_DateTime, Is_Falsity, FileName)
SELECT x.Person_ID, x.Card_No, x.Brush_Date, x.Brush_Time, x.Moc_No, x.Data_Flag, x.Brush_DateTime, 0, @fn
FROM (SELECT DISTINCT Person_ID, Card_No, Brush_Date, Brush_Time, Moc_No, Data_Flag, Brush_DateTime FROM #imp) x
WHERE NOT EXISTS (
  SELECT 1 FROM dbo.KQ_Download d WITH (READCOMMITTED)
  WHERE ((ISNULL(x.Person_ID,0)>0 AND d.Person_ID=x.Person_ID AND d.Brush_DateTime=x.Brush_DateTime)
      OR (ISNULL(x.Person_ID,0)<=0 AND d.Card_No=x.Card_No AND d.Brush_DateTime=x.Brush_DateTime))
)", SqlSession.P("@fn", srcName));
                        inserted += n;
                        processed += slice.Count;
                        var progress = parsed.TotalLines > 0 ? (int)Math.Min(99, (offset + slice.Count) * 100L / Math.Max(1, parsed.TotalLines)) : 100;
                        db.Exec("UPDATE dbo.BS_KqDownloadJob SET Progress=@p, Total=@tot, Row_Inserted=@ins, Row_Dup=@dup, Row_Bad=@bad, Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                            SqlSession.P("@p", progress), SqlSession.P("@tot", parsed.TotalLines), SqlSession.P("@ins", inserted),
                            SqlSession.P("@dup", Math.Max(0, processed - inserted)), SqlSession.P("@bad", parsed.Errors.Count + (cancelled ? 0 : 0)), SqlSession.P("@id", jobId));
                    }

                    string errorFile = null;
                    if (parsed.Errors.Count > 0)
                    {
                        var ep = SaveErrorCsv(parsed);
                        if (ep != null) errorFile = Path.GetFileName(ep);
                    }
                    var dup = Math.Max(0, processed - inserted) + (cancelled ? 0 : 0);
                    var minD = totalValid > 0 ? parsed.Valid.Min(v => v.BrushDate) : null;
                    var maxD = totalValid > 0 ? parsed.Valid.Max(v => v.BrushDate) : null;
                    int finalStatus = cancelled ? 5 : (parsed.Errors.Count > 0 ? (inserted > 0 ? 3 : 4) : 2);
                    var finalDetail = KqCommon.Json(new
                    {
                        errorFile,
                        errors = parsed.Errors.Take(300).ToList(),
                        minDate = minD,
                        maxDate = maxD,
                        hint = cancelled ? "作业已取消，已入库记录保留；导入记录未自动整理。" : ("本次入库 " + inserted + " 行，整理将重建区间刷卡串；如需整理请确认区间后执行。")
                    });
                    db.Exec(@"UPDATE dbo.BS_KqDownloadJob SET Status=@st, Progress=@prog, Row_Inserted=@ins, Row_Dup=@dup, Row_Bad=@bad, Detail=@dt, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE()
 WHERE Job_ID=@id AND Status<>5",
                        SqlSession.P("@st", finalStatus), SqlSession.P("@prog", cancelled ? 100 : 100), SqlSession.P("@ins", inserted),
                        SqlSession.P("@dup", dup), SqlSession.P("@bad", parsed.Errors.Count), SqlSession.P("@dt", finalDetail), SqlSession.P("@id", jobId));

                    using (var adb = KqCommon.OpenDb())
                        Att.Audit(adb, Att.Trim(job["Source_File"]), "data", "import-run", "BS_KqDownloadJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                            finalDetail, "文件导入完成：入库 " + inserted + "，重复 " + dup + "，错误 " + parsed.Errors.Count);
                }
                catch (Exception ex)
                {
                    try
                    {
                        db.Exec("UPDATE dbo.BS_KqDownloadJob SET Status=4, Detail=@dt, Finish_Time=GETDATE() WHERE Job_ID=@id AND Status<>5",
                            SqlSession.P("@dt", KqCommon.Json(new { error = ex.Message })), SqlSession.P("@id", jobId));
                    }
                    catch { }
                }
                finally
                {
                    try { if (!string.IsNullOrWhiteSpace(tempFile) && File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                }
            }
        }

        private static string EscSql(string s) => (s ?? string.Empty).Replace("'", "''");

        /* ==================== 整理（Data_Flag 识别 + 按日重建） ==================== */

        private static bool TransferLocked(SqlSession db, string accountCode)
        {
            try
            {
                return db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Account_Code=@ac AND Result=2", SqlSession.P("@ac", accountCode)) > 0;
            }
            catch { return false; }
        }

        public static AttResult DealPreview(string accountHeader, string userNo, KqDealRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var vr = ValidateDealRange(db, ctx, req, out var bgn, out var end); if (vr != null) return vr;
                return AttResult.Success(BuildDealPreview(db, ctx, bgn, end));
            }
        }

        private static AttResult ValidateDealRange(SqlSession db, AttAccountCtx ctx, KqDealRequest req, out DateTime bgn, out DateTime end)
        {
            bgn = end = DateTime.MinValue;
            if (req == null || string.IsNullOrWhiteSpace(req.DateBgn) || string.IsNullOrWhiteSpace(req.DateEnd))
                return KqCommon.Err(400, "41003", "整理区间不能为空（请选择开始与结束日期）");
            int maxDays = KqCommon.ConfigInt(db, "Kq.Data.DealMaxDays", 31);
            string msg;
            if (!KqCommon.CheckDateRange(req.DateBgn, req.DateEnd, maxDays, out bgn, out end, out msg))
                return KqCommon.Err(400, "41003", msg);
            if (!string.IsNullOrWhiteSpace(ctx.DateBgn) && string.CompareOrdinal(Att.DateText(bgn), ctx.DateBgn) < 0)
                return KqCommon.Err(400, "41003", "整理开始日期早于当前账套开始日期 " + ctx.DateBgn);
            if (!string.IsNullOrWhiteSpace(ctx.DateEnd) && string.CompareOrdinal(Att.DateText(end), ctx.DateEnd) > 0)
                return KqCommon.Err(400, "41003", "整理结束日期晚于当前账套结束日期 " + ctx.DateEnd);
            if (TransferLocked(db, ctx.AccountCode))
                return KqCommon.Err(409, "41014", "账套正处于结转窗口锁定状态，请结转完成后再整理");
            return null;
        }

        private const string NumericMocExpr = "CASE WHEN LEN(ISNULL(Moc_No,'')) BETWEEN 1 AND 9 AND Moc_No NOT LIKE '%[^0-9]%' THEN CONVERT(int, Moc_No) ELSE -1 END";

        private static Dictionary<string, object> BuildDealPreview(SqlSession db, AttAccountCtx ctx, DateTime bgn, DateTime end)
        {
            var outIn = KqCommon.ParamInt(db, "KQ_OutIn", 61);
            var outLeave = KqCommon.ParamInt(db, "KQ_OutLeave", 31);
            var b = Att.DateText(bgn); var e = Att.DateText(end);
            var p = new Dictionary<string, object> { ["@b"] = b, ["@e"] = e, ["@outIn"] = outIn, ["@outLeave"] = outLeave };

            var stats = db.QueryRows("SELECT COUNT(1) AS rawCount, SUM(CASE WHEN ISNULL(Data_Flag,0)<10 AND " + NumericMocExpr + ">=0 THEN 1 ELSE 0 END) AS flagChangeRows, SUM(CASE WHEN ISNULL(Data_Flag,0)<10 AND " + NumericMocExpr + "<0 THEN 1 ELSE 0 END) AS nonNumericMocRows FROM dbo.KQ_Download WHERE Brush_Date BETWEEN @b AND @e", p).FirstOrDefault();

            // 与 CS 回填 Person_ID 等价：优先原 Person_ID，否则按卡号找有效人员
            db.Exec("IF OBJECT_ID('tempdb..#kqpv') IS NOT NULL DROP TABLE #kqpv");
            // 注意：SQL Server 2008 R2 下带参数执行建临时表语句会导致临时表随 sp_executesql 结束而销毁，必须先无参 CREATE TABLE 再带参 INSERT
            db.Exec("CREATE TABLE #kqpv (Brush_Date varchar(10) NULL, Brush_Time varchar(5) NULL, pid int NULL, ef int NULL)");
            db.Exec(@"INSERT INTO #kqpv(Brush_Date, Brush_Time, pid, ef)
SELECT Brush_Date, Brush_Time, ISNULL(NULLIF(kd.Person_ID,0), ap.Person_ID) AS pid,
  CASE WHEN ISNULL(kd.Data_Flag,0)<10 AND " + NumericMocExpr.Replace("Moc_No", "kd.Moc_No") + @">=0
    THEN CASE WHEN " + NumericMocExpr.Replace("Moc_No", "kd.Moc_No") + @">=@outIn THEN 21 WHEN " + NumericMocExpr.Replace("Moc_No", "kd.Moc_No") + @">=@outLeave THEN 22 ELSE 10 END
    ELSE ISNULL(kd.Data_Flag,0) END AS ef
FROM dbo.KQ_Download kd
OUTER APPLY (SELECT TOP 1 sp.Person_ID FROM dbo.ST_Person sp WHERE sp.Card_No=kd.Card_No ORDER BY CASE WHEN ISNULL(sp.Is_Del,0)=0 THEN 0 ELSE 1 END, sp.Person_ID) ap
WHERE kd.Brush_Date BETWEEN @b AND @e", p);

            var agg = db.QueryRows(@"SELECT
 SUM(CASE WHEN ef>=10 AND ef<20 AND pid>0 THEN 1 ELSE 0 END) AS brushSrcRows,
 SUM(CASE WHEN ef=21 AND pid>0 THEN 1 ELSE 0 END) AS inSrcRows,
 SUM(CASE WHEN ef=22 AND pid>0 THEN 1 ELSE 0 END) AS outSrcRows,
 SUM(CASE WHEN ef>=10 AND ef<20 AND ISNULL(pid,0)<=0 THEN 1 ELSE 0 END) AS unmatchedBrushSrc,
 SUM(CASE WHEN ef IN (21,22) AND ISNULL(pid,0)<=0 THEN 1 ELSE 0 END) AS unmatchedInOutSrc,
 (SELECT COUNT(1) FROM (SELECT DISTINCT pid, Brush_Date FROM #kqpv WHERE ef>=10 AND ef<20 AND pid>0) a) AS brushGroups,
 (SELECT COUNT(1) FROM (SELECT DISTINCT pid, Brush_Date FROM #kqpv WHERE ef IN (21,22) AND pid>0) b) AS inOutGroups,
 (SELECT COUNT(DISTINCT pid) FROM #kqpv WHERE pid>0 AND ((ef>=10 AND ef<20) OR ef IN (21,22))) AS affectedPersons
 FROM #kqpv", p).FirstOrDefault();

            var rawCount = Att.Int(stats["rawCount"]);
            var flagChange = Att.Int(stats["flagChangeRows"]);
            var nonNumeric = Att.Int(stats["nonNumericMocRows"]);
            var willBrush = Att.Int(agg["brushGroups"]);
            var willInOut = Att.Int(agg["inOutGroups"]);
            var oldBrush = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_BrushCard WHERE Brush_Date BETWEEN @b AND @e", new Dictionary<string, object> { ["@b"] = b, ["@e"] = e });
            var oldInOut = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_InOutData WHERE Brush_Date BETWEEN @b AND @e", new Dictionary<string, object> { ["@b"] = b, ["@e"] = e });
            db.Exec("DROP TABLE #kqpv");

            var days = (end - bgn).Days + 1;
            var hashInput = string.Join("|", ctx.AccountCode, b, e, rawCount, flagChange, nonNumeric, Att.Int(agg["brushSrcRows"]), willBrush, willInOut, oldBrush, oldInOut);
            var token = KqCommon.Sha256Hex(hashInput);

            return new Dictionary<string, object>
            {
                ["dateBgn"] = b,
                ["dateEnd"] = e,
                ["days"] = days,
                ["rawCount"] = rawCount,
                ["flagChangeRows"] = flagChange,
                ["nonNumericMocRows"] = nonNumeric,
                ["unmatchedBrushRows"] = Att.Int(agg["unmatchedBrushSrc"]),
                ["unmatchedInOutRows"] = Att.Int(agg["unmatchedInOutSrc"]),
                ["brushSrcRows"] = Att.Int(agg["brushSrcRows"]),
                ["inSrcRows"] = Att.Int(agg["inSrcRows"]),
                ["outSrcRows"] = Att.Int(agg["outSrcRows"]),
                ["willWriteBrush"] = willBrush,
                ["willWriteInOut"] = willInOut,
                ["willWriteRows"] = willBrush + willInOut,
                ["willDeleteBrush"] = oldBrush,
                ["willDeleteInOut"] = oldInOut,
                ["willDeleteRows"] = oldBrush + oldInOut,
                ["affectedPersons"] = Att.Int(agg["affectedPersons"]),
                ["previewToken"] = token,
                ["canExecute"] = true,
                ["emptyHint"] = rawCount == 0 ? "区间内 KQ_Download 无原始数据；确认整理将按“清空该区间重建”语义删除已有整理结果。" : null,
                ["kqOutIn"] = outIn,
                ["kqOutLeave"] = outLeave
            };
        }

        public static AttResult Deal(string accountHeader, string userNo, KqDealRequest req)
        {
            if (req == null || !req.Confirm)
                return KqCommon.Err(400, "40003", "整理会按区间删除并重建刷卡串与外进外出串，请确认预演结果后勾选确认");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var vr = ValidateDealRange(db, ctx, req, out var bgn, out var end); if (vr != null) return vr;
                var lockRes = "KQ.Data.Deal." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 2000))
                    return KqCommon.Err(409, "41004", "同一账套已有整理作业正在执行，请稍后重试");

                try
                {
                    var b = Att.DateText(bgn); var e = Att.DateText(end);
                    var previewBefore = BuildDealPreviewMap(db, ctx, bgn, end);
                    string warning = null;
                    long jobId = 0;
                    db.Begin();
                    try
                    {
                        var kqCard = KqCommon.ParamInt(db, "KQ_Card", 10);
                        var outIn = KqCommon.ParamInt(db, "KQ_OutIn", 61);
                        var outLeave = KqCommon.ParamInt(db, "KQ_OutLeave", 31);
                        var p = new Dictionary<string, object> { ["@b"] = b, ["@e"] = e, ["@outIn"] = outIn, ["@outLeave"] = outLeave, ["@kcard"] = kqCard };

                        // 1) 回填 Person_ID（与 CS 一致：KQ_Card=10 按 Card_No 直接匹配，否则用 st_fn_ConvertCard）
                        db.Exec(@"UPDATE kd SET Person_ID=ap.Person_ID
 FROM dbo.KQ_Download kd
 OUTER APPLY (SELECT TOP 1 sp.Person_ID FROM dbo.ST_Person sp
   WHERE (@kcard=10 AND sp.Card_No=kd.Card_No) OR (@kcard<>10 AND dbo.st_fn_ConvertCard(sp.Card_No,@kcard)=kd.Card_No)
   ORDER BY CASE WHEN ISNULL(sp.Is_Del,0)=0 THEN 0 ELSE 1 END, sp.Person_ID) ap
 WHERE ISNULL(kd.Person_ID,0)<=0 AND ap.Person_ID IS NOT NULL AND kd.Brush_Date BETWEEN @b AND @e", p);

                        // 2) Data_Flag<10 且机号纯数字 -> 10/21/22；非数字机号跳过不改
                        var changedFlag = db.Exec("UPDATE dbo.KQ_Download SET Data_Flag = CASE WHEN " + NumericMocExpr + ">=@outIn THEN 21 WHEN " + NumericMocExpr + ">=@outLeave THEN 22 ELSE 10 END WHERE Brush_Date BETWEEN @b AND @e AND ISNULL(Data_Flag,0)<10 AND " + NumericMocExpr + ">=0", p);

                        var oldBrush = Att.Int(db.Scalar("SELECT COUNT(1) FROM dbo.KQ_BrushCard WHERE Brush_Date BETWEEN @b AND @e", new Dictionary<string, object> { ["@b"] = b, ["@e"] = e }));
                        var oldInOut = Att.Int(db.Scalar("SELECT COUNT(1) FROM dbo.KQ_InOutData WHERE Brush_Date BETWEEN @b AND @e", new Dictionary<string, object> { ["@b"] = b, ["@e"] = e }));

                        // 3) 单事务内删除区间并重建
                        db.Exec("DELETE FROM dbo.KQ_BrushCard WHERE Brush_Date BETWEEN @b AND @e", p);
                        db.Exec("DELETE FROM dbo.KQ_InOutData WHERE Brush_Date BETWEEN @b AND @e", p);

                        db.Exec("IF OBJECT_ID('tempdb..#kqd_agg') IS NOT NULL DROP TABLE #kqd_agg");
                        db.Exec("CREATE TABLE #kqd_agg(Person_ID int NOT NULL, Brush_Date varchar(10) NOT NULL, Card_No varchar(12) NULL, Data_Flag smallint, Brush_Time varchar(5) NULL)");
                        db.Exec(@"INSERT INTO #kqd_agg(Person_ID, Brush_Date, Card_No, Data_Flag, Brush_Time)
 SELECT Person_ID, Brush_Date, Card_No, Data_Flag, Brush_Time FROM dbo.KQ_Download
 WHERE Brush_Date BETWEEN @b AND @e AND ISNULL(Person_ID,0)>0 AND ((Data_Flag>=10 AND Data_Flag<20) OR Data_Flag=21 OR Data_Flag=22)", p);

                        // Brush_Data：Brush_Time + ' ' 拼接（与 CS for xml path 格式一致），上限 256 并统计截断
                        var brushAgg = db.QueryRows(@"
 SELECT a.Person_ID, a.Brush_Date, MIN(ISNULL(a.Card_No,'')) AS Card_No,
   (SELECT t.Brush_Time + ' ' FROM (SELECT DISTINCT Brush_Time FROM #kqd_agg d2 WHERE d2.Person_ID=a.Person_ID AND d2.Brush_Date=a.Brush_Date AND d2.Data_Flag>=10 AND d2.Data_Flag<20 AND ISNULL(d2.Brush_Time,'')<>'' ) t ORDER BY t.Brush_Time FOR XML PATH('')) AS RawData
 FROM #kqd_agg a WHERE a.Data_Flag>=10 AND a.Data_Flag<20
 GROUP BY a.Person_ID, a.Brush_Date", p);
                        var truncatedBrush = 0;
                        var brushRows = new List<string[]>();
                        foreach (var r in brushAgg)
                        {
                            var raw = Att.Trim(r["RawData"]);
                            if (raw.Length > 256) { truncatedBrush++; raw = raw.Substring(0, 256); }
                            brushRows.Add(new[] { Att.Int(r["Person_ID"]).ToString(CultureInfo.InvariantCulture), Att.Trim(r["Brush_Date"]), Att.Trim(r["Card_No"]), raw });
                        }
                        InsertBrushCardBatch(db, brushRows);

                        // InOut：21 写 Data_In，22 写 Data_Out（同一人日合并一行）
                        var ioAgg = db.QueryRows(@"
 SELECT a.Person_ID, a.Brush_Date, MIN(ISNULL(a.Card_No,'')) AS Card_No,
  (SELECT t.Brush_Time + ' ' FROM (SELECT DISTINCT Brush_Time FROM #kqd_agg d2 WHERE d2.Person_ID=a.Person_ID AND d2.Brush_Date=a.Brush_Date AND d2.Data_Flag=21 AND ISNULL(d2.Brush_Time,'')<>'' ) t ORDER BY t.Brush_Time FOR XML PATH('')) AS RawIn,
  (SELECT t.Brush_Time + ' ' FROM (SELECT DISTINCT Brush_Time FROM #kqd_agg d2 WHERE d2.Person_ID=a.Person_ID AND d2.Brush_Date=a.Brush_Date AND d2.Data_Flag=22 AND ISNULL(d2.Brush_Time,'')<>'' ) t ORDER BY t.Brush_Time FOR XML PATH('')) AS RawOut
 FROM #kqd_agg a WHERE a.Data_Flag=21 OR a.Data_Flag=22
 GROUP BY a.Person_ID, a.Brush_Date", p);
                        var truncatedInOut = 0;
                        var ioRows = new List<string[]>();
                        foreach (var r in ioAgg)
                        {
                            var ri = Att.Trim(r["RawIn"]); var ro = Att.Trim(r["RawOut"]);
                            if (ri.Length > 256) { truncatedInOut++; ri = ri.Substring(0, 256); }
                            if (ro.Length > 256) { truncatedInOut++; ro = ro.Substring(0, 256); }
                            ioRows.Add(new[] { Att.Int(r["Person_ID"]).ToString(CultureInfo.InvariantCulture), Att.Trim(r["Brush_Date"]), Att.Trim(r["Card_No"]), ri, ro });
                        }
                        InsertInOutBatch(db, ioRows);
                        db.Exec("IF OBJECT_ID('tempdb..#kqd_agg') IS NOT NULL DROP TABLE #kqd_agg");

                        var writtenBrush = brushRows.Count;
                        var writtenInOut = ioRows.Count;
                        var deletedRows = oldBrush + oldInOut;
                        var writtenRows = writtenBrush + writtenInOut;
                        if ((truncatedBrush + truncatedInOut) > 0)
                            warning = "有 " + (truncatedBrush + truncatedInOut) + " 组时刻串超过 256 字符已截断，可能导致计算少刷卡";

                        var prevW = Att.Int(previewBefore["willWriteRows"]);
                        var curW = writtenRows;
                        var diffPct = prevW == 0 ? (curW > 0 ? 100 : 0) : Math.Abs(curW - prevW) * 100.0 / prevW;
                        var tokenMismatch = !string.IsNullOrWhiteSpace(req.PreviewToken) && req.PreviewToken != Att.Trim(previewBefore["previewToken"]);
                        var previewChanged = diffPct > 5.0 || tokenMismatch;
                        if (previewChanged) warning = (string.IsNullOrEmpty(warning) ? "" : warning + "；") + "数据在预演后被改动（写入差异 " + diffPct.ToString("F1") + "%）";

                        var detail = KqCommon.Json(new
                        {
                            rawCount = Att.Int(previewBefore["rawCount"]),
                            changedFlag = changedFlag,
                            nonNumericMocRows = Att.Int(previewBefore["nonNumericMocRows"]),
                            oldBrushRows = oldBrush, oldInOutRows = oldInOut,
                            brushRows = writtenBrush, inOutRows = writtenInOut,
                            truncatedGroups = truncatedBrush + truncatedInOut,
                            previewToken = previewBefore["previewToken"],
                            previewChanged
                        });
                        jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqDownloadJob(Account_Code, Mode, Date_Bgn, Date_End, Status, Progress, Total, Deleted_Rows, Written_Rows, Row_Inserted, Row_Bad, Detail, Operator, Create_Time, Finish_Time, Heartbeat_Time)
OUTPUT INSERTED.Job_ID VALUES (@ac,'deal',@b,@e,2,100,@days,@del,@wr,0,0,@dt,@op,GETDATE(),GETDATE(),GETDATE())",
                            SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@b", b), SqlSession.P("@e", e),
                            SqlSession.P("@days", (end - bgn).Days + 1), SqlSession.P("@del", deletedRows), SqlSession.P("@wr", writtenRows),
                            SqlSession.P("@dt", detail), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50))));
                        db.Commit();

                        Att.Audit(db, userNo, "data", "deal", "KQ_BrushCard/KQ_InOutData", b + "~" + e,
                            KqCommon.Json(new { deletedBrush = oldBrush, deletedInOut = oldInOut }),
                            detail, "整理重建完成");
                        return AttResult.Success(new
                        {
                            jobId = KqCommon.MakeJobId("dl", jobId),
                            numericId = jobId,
                            mode = "deal",
                            status = 2,
                            statusText = "成功",
                            progress = 100,
                            deletedRows,
                            writtenRows,
                            deletedBrush = oldBrush,
                            deletedInOut = oldInOut,
                            writtenBrush,
                            writtenInOut,
                            changedFlag,
                            truncatedGroups = truncatedBrush + truncatedInOut,
                            previewChanged
                        }, warning);
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        db.Exec("INSERT INTO dbo.BS_KqDownloadJob(Account_Code, Mode, Date_Bgn, Date_End, Status, Deleted_Rows, Written_Rows, Detail, Operator, Create_Time, Finish_Time) VALUES (@ac,'deal',@b,@e,4,0,0,@dt,@op,GETDATE(),GETDATE())",
                            SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@b", req.DateBgn), SqlSession.P("@e", req.DateEnd),
                            SqlSession.P("@dt", KqCommon.Json(new { error = ex.Message })), SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)));
                    }
                    catch { }
                    Att.Audit(db, userNo, "data", "deal-fail", "整理失败", "", null, ex.Message, "整理失败已回滚");
                    return KqCommon.Err(500, "41000", "整理执行失败，事务已整体回滚：" + ex.Message);
                }
                finally
                {
                    Att.ReleaseAppLock(db, lockRes);
                }
            }
        }

        private static Dictionary<string, object> BuildDealPreviewMap(SqlSession db, AttAccountCtx ctx, DateTime bgn, DateTime end)
            => BuildDealPreview(db, ctx, bgn, end);

        private static void InsertBrushCardBatch(SqlSession db, List<string[]> rows)
        {
            for (var i = 0; i < rows.Count; i += 500)
            {
                var chunk = rows.Skip(i).Take(500).Select(r =>
                    "(" + r[0] + ",'" + EscSql(r[2]) + "','" + r[1] + "','" + EscSql(r[3]) + "')");
                db.Exec("INSERT INTO dbo.KQ_BrushCard(Person_ID, Card_No, Brush_Date, Brush_Data) VALUES " + string.Join(",", chunk));
            }
        }

        private static void InsertInOutBatch(SqlSession db, List<string[]> rows)
        {
            for (var i = 0; i < rows.Count; i += 500)
            {
                var fixedChunk = rows.Skip(i).Take(500).Select(r =>
                    "(" + r[0] + ",'" + EscSql(r[2]) + "','" + r[1] + "'," + (r[3].Length > 0 ? "'" + EscSql(r[3]) + "'" : "NULL") + "," + (r[4].Length > 0 ? "'" + EscSql(r[4]) + "'" : "NULL") + ")");
                db.Exec("INSERT INTO dbo.KQ_InOutData(Person_ID, Card_No, Brush_Date, Data_In, Data_Out) VALUES " + string.Join(",", fixedChunk));
            }
        }

        /* ==================== 导入与整理页查询 ==================== */

        public static AttResult Jobs(string accountHeader, string userNo, string mode, int page, int pageSize)
        {
            page = KqDataQuery.ClampPage(page); pageSize = KqDataQuery.ClampPageSize(pageSize, 100);
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx); if (err != null) return err;
                var p = new Dictionary<string, object>();
                var where = " 1=1 ";
                if (!string.IsNullOrWhiteSpace(mode)) { where += " AND Mode=@m"; p["@m"] = mode.Trim(); }
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqDownloadJob WHERE " + where, p);
                p["@r0"] = (page - 1) * pageSize + 1; p["@r1"] = page * pageSize;
                var items = db.QueryRows(@"SELECT * FROM (SELECT ROW_NUMBER() OVER (ORDER BY Job_ID DESC) AS _rn,
 Job_ID, Account_Code, Mode, Source_File, Date_Bgn, Date_End, Status, Progress, Total, Row_Inserted, Row_Dup, Row_Bad, Deleted_Rows, Written_Rows, Detail, Operator, Create_Time, Finish_Time
 FROM dbo.BS_KqDownloadJob WHERE " + where + ") x WHERE _rn BETWEEN @r0 AND @r1 ORDER BY _rn", p).Select(MapDownloadJob).ToList();
                return AttResult.Success(new { items, total, page, pageSize });
            }
        }

        public static object MapDownloadJob(Dictionary<string, object> r)
        {
            var st = Att.Int(r["Status"]);
            var detStr = Att.Trim(r["Detail"]);
            Dictionary<string, object> detObj = KqCommon.JsonParse<Dictionary<string, object>>(detStr, null);
            string msg = detObj != null && detObj.ContainsKey("hint") ? Att.Trim(detObj["hint"]) : (detObj != null && detObj.ContainsKey("error") ? Att.Trim(detObj["error"]) : null);
            return new
            {
                jobId = KqCommon.MakeJobId("dl", Convert.ToInt64(r["Job_ID"])),
                numericId = Convert.ToInt64(r["Job_ID"]),
                kind = "download",
                accountCode = Att.Trim(r["Account_Code"]),
                mode = Att.Trim(r["Mode"]),
                modeText = Att.Trim(r["Mode"]) == "file" ? "文件导入" : "整理",
                sourceFile = Att.Trim(r["Source_File"]),
                dateBgn = Att.Trim(r["Date_Bgn"]),
                dateEnd = Att.Trim(r["Date_End"]),
                status = st,
                statusText = KqCommon.JobStatusText(st),
                progress = Att.Int(r["Progress"]),
                total = Att.Int(r["Total"]),
                percent = st == 2 ? 100 : (Att.Int(r["Total"]) > 0 ? Math.Min(100, (int)Math.Round(Att.Int(r["Progress"]) * 100.0 / Math.Max(1, Att.Int(r["Total"])))) : 0),
                rowInserted = Att.Int(r["Row_Inserted"]),
                rowDup = Att.Int(r["Row_Dup"]),
                rowBad = Att.Int(r["Row_Bad"]),
                deletedRows = Att.Int(r["Deleted_Rows"]),
                writtenRows = Att.Int(r["Written_Rows"]),
                detail = detStr,
                message = msg,
                errorFile = detObj != null && detObj.ContainsKey("errorFile") ? Att.Trim(detObj["errorFile"]) : "",
                @operator = Att.Trim(r["Operator"]),
                createTime = KqDataQuery.FormatDt(r["Create_Time"]),
                finishTime = KqDataQuery.FormatDt(r["Finish_Time"]),
                cancellable = st == 0 || st == 1
            };
        }
    }
}

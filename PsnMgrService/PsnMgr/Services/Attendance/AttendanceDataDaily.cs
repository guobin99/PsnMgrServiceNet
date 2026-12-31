using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>每日考勤重算（封装 KQ_pd_CalcDaily）：预演、创建作业、后台按“天×人员批次”分片执行。</summary>
    public static class KqDataDailyCalc
    {
        private static bool TransferLocked(SqlSession db, string accountCode)
        {
            try { return db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqAccountOp WHERE Account_Code=@ac AND Result=2", SqlSession.P("@ac", accountCode)) > 0; }
            catch { return false; }
        }

        public static void RecoverStaleJobs(SqlSession db)
        {
            try
            {
                db.Exec("UPDATE dbo.BS_KqCalcJob SET Status=4, Message='执行超时或进程中断（心跳超过5分钟）', Finish_Time=GETDATE() WHERE Status=1 AND (Heartbeat_Time IS NULL OR Heartbeat_Time < DATEADD(minute,-5,GETDATE()))");
            }
            catch { }
        }

        /// <summary>解析重算人员范围：与数据权限求交集；PersonIds 指定时只取其中可见且有考勤档案者；忽略越权并计数。</summary>
        private static List<int> ResolvePersons(SqlSession db, string userNo, KqCalcRequest req, out int ignoredCount)
        {
            var deptFilter = KqCommon.ResolveDeptFilter(db, userNo, req.DeptId, req.DeptIds, out var allowed, out var unrestricted, out _);
            var p = new Dictionary<string, object>();
            var sql = "SELECT p.Person_ID FROM dbo.ST_Person p INNER JOIN dbo.KQ_Person kp ON kp.Person_ID=p.Person_ID WHERE ISNULL(p.Is_Del,0)=0";
            sql += KqCommon.DeptPredicate(deptFilter, unrestricted, "p.Dept_ID", false);
            sql += " ORDER BY p.Person_ID";
            var candidates = new HashSet<int>(db.QueryRows(sql).Select(r => Att.Int(r["Person_ID"])).Where(x => x > 0));
            ignoredCount = 0;
            List<int> result;
            if (req.PersonIds != null && req.PersonIds.Count > 0)
            {
                result = req.PersonIds.Where(x => x > 0).Distinct().Where(x => candidates.Contains(x)).OrderBy(x => x).ToList();
                ignoredCount = req.PersonIds.Distinct().Count(x => x > 0 && !candidates.Contains(x));
            }
            else
            {
                result = candidates.OrderBy(x => x).ToList();
            }
            return result;
        }

        private static AttResult ValidateCalc(SqlSession db, AttAccountCtx ctx, string userNo, KqCalcRequest req,
            out DateTime bgn, out DateTime end, out List<int> persons, out int ignored, out int bAudit)
        {
            bgn = end = DateTime.MinValue; persons = new List<int>(); ignored = 0; bAudit = 0;
            if (req == null || string.IsNullOrWhiteSpace(req.DateBgn) || string.IsNullOrWhiteSpace(req.DateEnd))
                return KqCommon.Err(400, "41003", "重算日期不能为空（必须选择开始与结束日期）");
            string msg;
            if (!KqCommon.CheckDateRange(req.DateBgn, req.DateEnd, 92, out bgn, out end, out msg))
                return KqCommon.Err(400, "41003", msg);
            var isAdmin = Att.IsAdmin(db, userNo);
            var days = (end - bgn).Days + 1;
            if (days > 31 && !isAdmin)
                return KqCommon.Err(400, "41003", "重算跨度超过 31 天仅管理员可执行（当前 " + days + " 天）");
            if (!string.IsNullOrWhiteSpace(ctx.DateBgn) && string.CompareOrdinal(Att.DateText(bgn), ctx.DateBgn) < 0)
                return KqCommon.Err(400, "41003", "重算开始日期不得早于账套开始日期 " + ctx.DateBgn);
            if (!string.IsNullOrWhiteSpace(ctx.DateEnd) && string.CompareOrdinal(Att.DateText(end), ctx.DateEnd) > 0)
                return KqCommon.Err(400, "41003", "重算结束日期不得晚于账套结束日期 " + ctx.DateEnd);
            if (TransferLocked(db, ctx.AccountCode))
                return KqCommon.Err(409, "41014", "账套正处于结转窗口锁定状态，暂不能重算");
            bAudit = KqCommon.ParamInt(db, "Is_Auditing", 0) != 0 ? 1 : 0;
            persons = ResolvePersons(db, userNo, req, out ignored);
            return null;
        }

        private static int CountDeleteRows(SqlSession db, string suffix, DateTime bgn, DateTime end, List<int> personIds)
        {
            if (personIds.Count == 0) return 0;
            db.Exec("IF OBJECT_ID('tempdb..#kqd_p') IS NOT NULL DROP TABLE #kqd_p");
            db.Exec("CREATE TABLE #kqd_p(Person_ID int NOT NULL PRIMARY KEY)");
            for (var i = 0; i < personIds.Count; i += 1000)
            {
                var vals = string.Join(",", personIds.Skip(i).Take(1000).Select(x => "(" + x.ToString(CultureInfo.InvariantCulture) + ")"));
                db.Exec("INSERT INTO #kqd_p(Person_ID) VALUES " + vals);
            }
            var n = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Daily" + suffix + " d INNER JOIN #kqd_p t ON t.Person_ID=d.Person_ID WHERE d.Worktime_Date BETWEEN @b AND @e",
                SqlSession.P("@b", Att.DateText(bgn)), SqlSession.P("@e", Att.DateText(end)));
            db.Exec("DROP TABLE #kqd_p");
            return n;
        }

        public static AttResult CalcPreview(string accountHeader, string userNo, KqCalcRequest req)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                RecoverStaleJobs(db);
                var verr = ValidateCalc(db, ctx, userNo, req, out var bgn, out var end, out var persons, out var ignored, out var bAudit);
                if (verr != null) return verr;
                var suffix = KqCommon.Suffix(ctx);
                var willDelete = CountDeleteRows(db, suffix, bgn, end, persons);
                var running = db.QueryRows("SELECT TOP 1 Job_ID, Status, Date_Bgn, Date_End FROM dbo.BS_KqCalcJob WHERE Account_Code=@ac AND Status IN (0,1) ORDER BY Job_ID DESC",
                    SqlSession.P("@ac", ctx.AccountCode)).FirstOrDefault();
                var b = Att.DateText(bgn); var e = Att.DateText(end);
                var billCount = CountBillsInRange(db, b, e);
                var lastDeal = db.Scalar("SELECT MAX(Finish_Time) FROM dbo.BS_KqDownloadJob WHERE Mode='deal' AND Status IN (2,3)");
                var batchSize = KqCommon.ConfigInt(db, "Kq.Data.CalcBatchSize", 200);
                if (batchSize < 1) batchSize = 200;
                var days = (end - bgn).Days + 1;
                var slices = days * Math.Max(1, (persons.Count + batchSize - 1) / batchSize);
                var hash = KqCommon.Sha256Hex(string.Join("|", ctx.AccountCode, b, e, persons.Count, willDelete, billCount, bAudit, persons.Take(50).FirstOrDefault()));
                var data = new
                {
                    dateBgn = b,
                    dateEnd = e,
                    days,
                    personCount = persons.Count,
                    ignoredPersons = ignored,
                    willDeleteRows = willDelete,
                    willWritePersonDays = persons.Count * days,
                    billCount,
                    bAudit,
                    bAuditText = bAudit == 1 ? "开启（只取审核通过单据）" : "关闭（全部单据参与）",
                    tableSuffix = suffix,
                    lastDealTime = KqDataQuery.FormatDt(lastDeal),
                    estimatedSlices = slices,
                    batchSize,
                    previewHash = hash,
                    canSubmit = running == null && persons.Count > 0,
                    runningJobId = running != null ? KqCommon.MakeJobId("calc", Convert.ToInt64(running["Job_ID"])) : null,
                    warning = running != null ? "该账套已有重算作业排队或执行中，提交将被拒绝（41004）" : (persons.Count == 0 ? "所选范围内无可重算人员" : "重算将先删除所选日期与人员范围内的日报再重新写入，已提交分片不可撤销"),
                    hint = bAudit == 0 ? "当前未开启单据审核过滤（Is_Auditing=0），未审核单据也会参与计算" : null
                };
                return AttResult.Success(data);
            }
        }

        public static int CountBillsInRange(SqlSession db, string bgn, string end)
        {
            var pairs = new[]
            {
                new[] { "KQ_Leave", "Leave_Date" },
                new[] { "KQ_SupplyTime", "Supply_Date" },
                new[] { "KQ_Overtime", "Over_Date" },
                new[] { "KQ_AdjustClass", "Adjust_Date" },
                new[] { "KQ_AdjustRest", "Adjust_Date" },
                new[] { "KQ_FillAttend", "Fill_Date" }
            };
            var terms = new List<string>();
            foreach (var pair in pairs)
            {
                if (db.ScalarInt("SELECT COUNT(1) FROM sys.tables t INNER JOIN sys.columns c ON c.object_id=t.object_id WHERE t.name=@tn AND c.name=@cn AND t.name NOT LIKE '%History'",
                    SqlSession.P("@tn", pair[0]), SqlSession.P("@cn", pair[1])) > 0)
                    terms.Add("(SELECT COUNT(1) FROM dbo." + pair[0] + " WHERE CONVERT(varchar(10), " + pair[1] + ", 23) BETWEEN '" + bgn + "' AND '" + end + "')");
            }
            if (terms.Count == 0) return 0;
            return db.ScalarInt("SELECT " + string.Join("+", terms));
        }

        public static AttResult CreateCalc(string accountHeader, string userNo, KqCalcRequest req)
        {
            if (req == null || !req.Confirm)
                return KqCommon.Err(400, "40003", "重算会先删除再写入日报，请先预演并确认覆盖范围（confirm=true）");
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, true, out var ctx); if (err != null) return err;
                var verr = ValidateCalc(db, ctx, userNo, req, out var bgn, out var end, out var persons, out var ignored, out var bAudit);
                if (verr != null) return verr;
                if (persons.Count == 0) return KqCommon.Err(400, "41000", "所选范围内没有可重算的人员（请检查人员或部门选择）");

                long jobId = 0;
                db.Begin();
                try
                {
                    var existing = db.QueryRows(@"SELECT TOP 1 Job_ID FROM dbo.BS_KqCalcJob WITH (UPDLOCK, HOLDLOCK)
 WHERE Account_Code=@ac AND Status IN (0,1)", SqlSession.P("@ac", ctx.AccountCode)).FirstOrDefault();
                    if (existing != null)
                    {
                        db.Rollback();
                        return KqCommon.Err(409, "41004", "该账套已有重算作业正在排队或执行中，请稍后再试", new { runningJobId = KqCommon.MakeJobId("calc", Convert.ToInt64(existing["Job_ID"])) });
                    }
                    var b = Att.DateText(bgn); var e = Att.DateText(end);
                    var batchSize = KqCommon.ConfigInt(db, "Kq.Data.CalcBatchSize", 200);
                    if (batchSize < 1) batchSize = 200;
                    var slices = ((end - bgn).Days + 1) * ((persons.Count + batchSize - 1) / batchSize);
                    var lastDealTime = KqDataQuery.FormatDt(db.Scalar("SELECT MAX(Finish_Time) FROM dbo.BS_KqDownloadJob WHERE Mode='deal' AND Status IN (2,3)"));
                    var paramJson = KqCommon.Json(new
                    {
                        personIds = persons,
                        batchSize,
                        ignored,
                        startDealTime = lastDealTime,
                        failedList = new List<object>()
                    });
                    jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqCalcJob(Account_Code, Date_Bgn, Date_End, Person_Count, bAudit, TableSuffix, Status, Progress, Total, Deleted_Rows, Inserted_Rows, FailedSlices, Operator, Create_Time, Param_Json, Message, Heartbeat_Time)
OUTPUT INSERTED.Job_ID VALUES (@ac,@b,@e,@pc,@ba,'',0,0,@tot,0,0,0,@op,GETDATE(),@pj,'排队中',GETDATE())",
                        SqlSession.P("@ac", ctx.AccountCode), SqlSession.P("@b", b), SqlSession.P("@e", e),
                        SqlSession.P("@pc", persons.Count), SqlSession.P("@ba", bAudit), SqlSession.P("@tot", slices),
                        SqlSession.P("@op", KqCommon.TrimTo(userNo, 50)), SqlSession.P("@pj", paramJson)));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                Att.Audit(db, userNo, "data", "calc-create", "BS_KqCalcJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                    KqCommon.Json(new { dateBgn = req.DateBgn, dateEnd = req.DateEnd, personCount = persons.Count, bAudit }), "创建日报重算作业");
                return AttResult.Success(new
                {
                    jobId = KqCommon.MakeJobId("calc", jobId),
                    numericId = jobId,
                    status = 0,
                    statusText = "排队中",
                    progress = 0,
                    personCount = persons.Count,
                    bAudit,
                    tableSuffix = ""
                }, "重算作业已创建，按日期与人员分批执行；可在作业进度中取消");
            }
        }

        public static bool ProcessOneCalcJob()
        {
            long jobId = 0;
            using (var db = KqCommon.OpenDb())
            {
                RecoverStaleJobs(db);
                db.Begin();
                try
                {
                    var row = db.QueryRows("SELECT TOP 1 Job_ID FROM dbo.BS_KqCalcJob WITH (UPDLOCK, READPAST) WHERE Status=0 ORDER BY Job_ID").FirstOrDefault();
                    if (row == null) { db.Rollback(); return false; }
                    jobId = Convert.ToInt64(row["Job_ID"]);
                    db.Exec("UPDATE dbo.BS_KqCalcJob SET Status=1, Heartbeat_Time=GETDATE(), Message='执行中' WHERE Job_ID=@id AND Status=0", SqlSession.P("@id", jobId));
                    db.Commit();
                }
                catch { db.Rollback(); throw; }
            }
            RunCalcJob(jobId);
            return true;
        }

        private static void RunCalcJob(long jobId)
        {
            string accountCode = "", bStr = "", eStr = "", tableSuffix = "", startDealTime = "";
            int bAudit = 0, batchSize = 200;
            List<int> allPersons = new List<int>();
            List<object> failedList = new List<object>();

            using (var readDb = KqCommon.OpenDb())
            {
                var row = readDb.QueryRows("SELECT * FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)).FirstOrDefault();
                if (row == null) return;
                accountCode = Att.Trim(row["Account_Code"]);
                bStr = Att.Trim(row["Date_Bgn"]); eStr = Att.Trim(row["Date_End"]);
                bAudit = Att.Int(row["bAudit"]); tableSuffix = Att.Trim(row["TableSuffix"]);
                var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(row["Param_Json"]), new Dictionary<string, object>());
                if (pj != null && pj.TryGetValue("personIds", out var pl) && pl is System.Text.Json.JsonElement el && el.ValueKind == System.Text.Json.JsonValueKind.Array)
                    allPersons = el.EnumerateArray().Where(x => x.TryGetInt32(out var v)).Select(x => x.GetInt32()).ToList();
                else if (pj != null && pj.TryGetValue("personIds", out var pl2) && pl2 is System.Collections.IEnumerable en)
                    foreach (var item in en) allPersons.Add(Att.Int(item));
                if (pj != null)
                {
                    if (pj.TryGetValue("batchSize", out var bs) && int.TryParse(Att.Str(bs), out var bsi) && bsi > 0) batchSize = bsi;
                    if (pj.TryGetValue("startDealTime", out var sdt)) startDealTime = Att.Trim(sdt);
                }
            }

            if (allPersons.Count == 0)
            {
                using (var db = KqCommon.OpenDb())
                    db.Exec("UPDATE dbo.BS_KqCalcJob SET Status=4, Finish_Time=GETDATE(), Message='无可执行人员' WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                return;
            }

            long deletedTotal = 0, insertedTotal = 0;
            var doneSlices = 0;
            DateTime curBgn = DateTime.ParseExact(bStr, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTime endDate = DateTime.ParseExact(eStr, "yyyy-MM-dd", CultureInfo.InvariantCulture);

            using (var db = KqCommon.OpenDb())
            {
                for (var day = curBgn; day <= endDate; day = day.AddDays(1))
                {
                    for (var off = 0; off < allPersons.Count; off += batchSize)
                    {
                        var status = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                        if (status == 5)
                        {
                            db.Exec("UPDATE dbo.BS_KqCalcJob SET Message=@m, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                                SqlSession.P("@m", "已取消：已提交分片保留，建议对未完成区间重新重算"), SqlSession.P("@id", jobId));
                            Att.Audit(db, Att.Trim(db.Scalar("SELECT Operator FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId))), "data", "calc-cancel", "BS_KqCalcJob", jobId.ToString(CultureInfo.InvariantCulture), null, null, "重算作业取消");
                            return;
                        }

                        var slice = allPersons.Skip(off).Take(batchSize).ToList();
                        var dText = Att.DateText(day);
                        var inList = string.Join(",", slice);
                        try
                        {
                            var sliceDel = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Daily" + tableSuffix + " WHERE Worktime_Date=@d AND Person_ID IN (" + inList + ")", SqlSession.P("@d", dText));
                            // KQ_pd_CalcDaily 不会 DROP #Person，每片执行前显式清理，防止上一片人员残留叠加
                            db.Exec("IF OBJECT_ID('tempdb..#Person') IS NOT NULL DROP TABLE #Person;");
                            db.Exec("EXEC dbo.KQ_pd_CalcDaily @DateBgn=@d1, @DateEnd=@d2, @PersonList=@pl, @bAudit=@ba, @BCardForget=0, @TableSuffix=@ts",
                                new Dictionary<string, object>
                                {
                                    ["@d1"] = dText, ["@d2"] = dText,
                                    ["@pl"] = string.Join(",", slice),
                                    ["@ba"] = bAudit, ["@ts"] = tableSuffix
                                });
                            var sliceIns = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Daily" + tableSuffix + " WHERE Worktime_Date=@d AND Person_ID IN (" + inList + ")", SqlSession.P("@d", dText));
                            deletedTotal += sliceDel;
                            insertedTotal += sliceIns;
                        }
                        catch (Exception ex)
                        {
                            failedList.Add(new { date = dText, personCount = slice.Count, firstPersonId = slice[0], error = Att.Cut(ex.Message, 200) });
                        }

                        doneSlices++;
                        var msg = failedList.Count == 0 ? ("已完成 " + doneSlices + " 个分片") : ("已完成 " + doneSlices + " 个分片，失败 " + failedList.Count + " 片");
                        db.Exec("UPDATE dbo.BS_KqCalcJob SET Progress=@pg, Deleted_Rows=@del, Inserted_Rows=@ins, FailedSlices=@fs, Message=@m, Heartbeat_Time=GETDATE() WHERE Job_ID=@id AND Status=1",
                            SqlSession.P("@pg", doneSlices), SqlSession.P("@del", deletedTotal), SqlSession.P("@ins", insertedTotal),
                            SqlSession.P("@fs", failedList.Count), SqlSession.P("@m", KqCommon.TrimTo(msg, 400)), SqlSession.P("@id", jobId));
                    }
                }

                var curSt = Att.Int(db.Scalar("SELECT Status FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)), 1);
                int finalStatus = curSt == 5 ? 5 : (failedList.Count == 0 ? 2 : (insertedTotal > 0 ? 3 : 4));
                var nowDeal = KqDataQuery.FormatDt(db.Scalar("SELECT MAX(Finish_Time) FROM dbo.BS_KqDownloadJob WHERE Mode='deal' AND Status IN (2,3)"));
                string finalMsg = failedList.Count == 0 ? "重算完成" : ("重算完成，失败分片 " + failedList.Count + " 个");
                if (curSt == 5) finalMsg = "已取消：已提交分片保留";
                if (!string.IsNullOrEmpty(startDealTime) && !string.IsNullOrEmpty(nowDeal) && string.CompareOrdinal(nowDeal, startDealTime) > 0)
                    finalMsg += "；计算期间刷卡数据被整理，建议重算";

                // 将失败片明细并入 Param_Json 供前端查看
                var pjRow = db.Scalar("SELECT Param_Json FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId));
                var pjDict = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(pjRow), new Dictionary<string, object>()) ?? new Dictionary<string, object>();
                pjDict["failedList"] = failedList;
                pjDict["finalMessage"] = finalMsg;

                db.Exec("UPDATE dbo.BS_KqCalcJob SET Status=@st, Deleted_Rows=@del, Inserted_Rows=@ins, FailedSlices=@fs, Message=@m, Param_Json=@pj, Finish_Time=GETDATE(), Heartbeat_Time=GETDATE() WHERE Job_ID=@id",
                    SqlSession.P("@st", finalStatus), SqlSession.P("@del", deletedTotal), SqlSession.P("@ins", insertedTotal),
                    SqlSession.P("@fs", failedList.Count), SqlSession.P("@m", KqCommon.TrimTo(finalMsg, 480)), SqlSession.P("@pj", KqCommon.Json(pjDict)), SqlSession.P("@id", jobId));

                var op = Att.Trim(db.Scalar("SELECT Operator FROM dbo.BS_KqCalcJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)));
                Att.Audit(db, op, "data", "calc-done", "BS_KqCalcJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                    KqCommon.Json(new { finalStatus, deletedTotal, insertedTotal, failed = failedList.Count }), finalMsg);
            }
        }

        public static object MapCalcJob(Dictionary<string, object> r)
        {
            var st = Att.Int(r["Status"]);
            var pj = KqCommon.JsonParse<Dictionary<string, object>>(Att.Trim(r["Param_Json"]), null);
            object failedList = null;
            if (pj != null && pj.TryGetValue("failedList", out var fl)) failedList = fl;
            var total = Att.Int(r["Total"]); var prog = Att.Int(r["Progress"]);
            return new
            {
                jobId = KqCommon.MakeJobId("calc", Convert.ToInt64(r["Job_ID"])),
                numericId = Convert.ToInt64(r["Job_ID"]),
                kind = "calc",
                accountCode = Att.Trim(r["Account_Code"]),
                dateBgn = Att.Trim(r["Date_Bgn"]),
                dateEnd = Att.Trim(r["Date_End"]),
                personCount = Att.Int(r["Person_Count"]),
                bAudit = Att.Int(r["bAudit"]),
                tableSuffix = Att.Trim(r["TableSuffix"]),
                status = st,
                statusText = KqCommon.JobStatusText(st),
                progress = prog,
                total,
                percent = total > 0 ? Math.Min(100, (int)Math.Round(prog * 100.0 / total)) : (st == 2 ? 100 : 0),
                deletedRows = Att.Int(r["Deleted_Rows"]),
                insertedRows = Att.Int(r["Inserted_Rows"]),
                failedSlices = Att.Int(r["FailedSlices"]),
                failedList,
                message = Att.Trim(r["Message"]),
                @operator = Att.Trim(r["Operator"]),
                createTime = KqDataQuery.FormatDt(r["Create_Time"]),
                finishTime = KqDataQuery.FormatDt(r["Finish_Time"]),
                cancellable = st == 0 || st == 1,
                result = new { deletedRows = Att.Int(r["Deleted_Rows"]), insertedRows = Att.Int(r["Inserted_Rows"]), failedSlices = Att.Int(r["FailedSlices"]), message = Att.Trim(r["Message"]), failedList }
            };
        }
    }
}

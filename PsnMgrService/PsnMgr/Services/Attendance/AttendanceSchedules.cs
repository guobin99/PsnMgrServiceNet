using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>安排班次：按班次安排（写 KQ_Person.Class_No）与按 31 天日历排班（写 KQ_DefineClassSub），含异步作业与进度查询。</summary>
    public static class AttendanceSchedules
    {
        private const string LockJob = "KQ.Schedule.Job";
        private const string LockWorker = "KQ.Schedule.Worker";
        private const string Pending = "PENDING";
        private const int ChunkSize = 100;

        private class JobRow
        {
            public long JobId { get; set; }
            public int JobType { get; set; }
            public string AccountCode { get; set; }
            public string StartDate { get; set; }
            public string ClassNo { get; set; }
            public string ScopeDesc { get; set; }
            public int Total { get; set; }
            public int Done { get; set; }
            public int Failed { get; set; }
            public int Status { get; set; }
            public string Operator { get; set; }
            public DateTime? CreateTime { get; set; }
            public DateTime? FinishTime { get; set; }
            public string Message { get; set; }
        }

        private class PersonLite
        {
            public int PersonId { get; set; }
            public string PersonNo { get; set; }
            public string PersonName { get; set; }
            public string DeptName { get; set; }
            public int DeptId { get; set; }
            public string ClassNo { get; set; }
            public int PersonState { get; set; }
        }

        private static string DateText(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
        }

        private static string StatusText(int status)
        {
            return status == 0 ? "排队中" : status == 1 ? "运行中" : status == 2 ? "成功" : status == 3 ? "部分失败" : status == 4 ? "已取消" : "未知";
        }

        private static JobRow MapJob(Dictionary<string, object> r)
        {
            if (r == null) return null;
            return new JobRow
            {
                JobId = Convert.ToInt64(r["Job_ID"], CultureInfo.InvariantCulture),
                JobType = Att.Int(r["Job_Type"]),
                AccountCode = Att.Str(r["Account_Code"]),
                StartDate = r["Start_Date"] == null ? null : Att.Str(r["Start_Date"]),
                ClassNo = r["Class_No"] == null ? null : Att.Str(r["Class_No"]),
                ScopeDesc = r["Scope_Desc"] == null ? null : Att.Str(r["Scope_Desc"]),
                Total = Att.Int(r["Total"]),
                Done = Att.Int(r["Done"]),
                Failed = Att.Int(r["Failed"]),
                Status = Att.Int(r["Status"]),
                Operator = r["Operator"] == null ? null : Att.Str(r["Operator"]),
                CreateTime = r["Create_Time"] == null ? (DateTime?)null : Convert.ToDateTime(r["Create_Time"]),
                FinishTime = r["Finish_Time"] == null ? (DateTime?)null : Convert.ToDateTime(r["Finish_Time"]),
                Message = r["Message"] == null ? null : Att.Str(r["Message"]),
            };
        }

        private static JobRow LoadJob(SqlSession db, long jobId)
        {
            return MapJob(db.QuerySingleRow("SELECT * FROM dbo.BS_KqScheduleJob WHERE Job_ID=@id", SqlSession.P("@id", jobId)));
        }

        private static object JobDto(JobRow j)
        {
            return new
            {
                jobId = j.JobId,
                jobType = j.JobType,
                jobTypeText = j.JobType == 1 ? "按班次安排" : j.JobType == 2 ? "日历排班" : "批量改资料",
                accountCode = j.AccountCode,
                startDate = j.StartDate,
                classNo = j.ClassNo,
                scopeDesc = j.ScopeDesc,
                total = j.Total,
                done = j.Done,
                failed = j.Failed,
                pending = Math.Max(0, j.Total - j.Done - j.Failed),
                progress = j.Total <= 0 ? 100 : (int)Math.Min(100, Math.Round(100.0 * (j.Done + j.Failed) / j.Total)),
                status = j.Status,
                statusText = StatusText(j.Status),
                @operator = j.Operator,
                createTime = DateText(j.CreateTime),
                finishTime = DateText(j.FinishTime),
                message = j.Message,
                async = true,
            };
        }

        private static int Threshold(SqlSession db)
        {
            var value = Att.ConfigInt(db, "Kq.Schedule.AsyncThreshold", 200);
            return value < 1 ? 200 : value;
        }

        private static Dictionary<string, object> ClassInfo(SqlSession db, string classNo, out string error)
        {
            error = null;
            var r = db.QuerySingleRow("SELECT Class_Type, Class_No, Class_Name FROM dbo.V_KQClassInfo WHERE Class_No=@no", SqlSession.P("@no", classNo ?? string.Empty));
            if (r == null) { error = "班次[" + (classNo ?? string.Empty).Trim() + "]不存在，请先在班次设置中创建"; return null; }
            return new Dictionary<string, object> { { "type", Att.Str(r["Class_Type"]) }, { "no", Att.Str(r["Class_No"]) }, { "name", Att.Str(r["Class_Name"]) } };
        }

        private static List<PersonLite> LoadPersons(SqlSession db, IEnumerable<int> ids)
        {
            var idList = ids.Distinct().ToList();
            if (idList.Count == 0) return new List<PersonLite>();
            var all = db.QueryRows(@"
SELECT p.Person_ID, p.Class_No, p.Person_State, sp.Person_No, sp.Person_Name, ISNULL(sp.Dept_ID,0) AS Dept_ID, d.Dept_Name
  FROM dbo.KQ_Person p LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=p.Person_ID LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID").Select(r => new PersonLite
            {
                PersonId = Att.Int(r["Person_ID"]),
                PersonNo = r["Person_No"] == null ? string.Empty : Att.Str(r["Person_No"]),
                PersonName = r["Person_Name"] == null ? string.Empty : Att.Str(r["Person_Name"]),
                DeptId = Att.Int(r["Dept_ID"]),
                DeptName = r["Dept_Name"] == null ? string.Empty : Att.Str(r["Dept_Name"]),
                ClassNo = r["Class_No"] == null ? string.Empty : Att.Str(r["Class_No"]),
                PersonState = Att.Int(r["Person_State"]),
            }).ToDictionary(p => p.PersonId);
            return idList.Where(all.ContainsKey).Select(id => all[id]).ToList();
        }

        private static Dictionary<string, string> ClassNameMap(SqlSession db, IEnumerable<string> classNos)
        {
            var list = classNos.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 班次数量很小，直接全量映射，避免 IN 参数化兼容问题
            return db.QueryRows("SELECT Class_No, Class_Name FROM dbo.V_KQClassInfo")
                .GroupBy(r => Att.Str(r["Class_No"]), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Att.Str(g.First()["Class_Name"]), StringComparer.OrdinalIgnoreCase);
        }

        /* ==================== 已排班人员 ==================== */

        public static AttResult ListAssigned(string classNo, int page, int pageSize, string keyword, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = (classNo ?? string.Empty).Trim().ToUpperInvariant();
                if (no.Length == 0) return AttResult.Fail(400, "40001", "classNo 不能为空");
                string err;
                var info = ClassInfo(db, no, out err);
                if (info == null) return AttResult.Fail(409, Att.CodeShift, err);
                page = Math.Max(1, page); pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                var names = ClassNameMap(db, new[] { no });
                var rows = db.QueryRows(@"
SELECT p.Person_ID, p.Class_No, p.Worktime_Mode, p.Overtime_Mode, p.Rest_Mode, p.Rest_Days, p.Person_State,
       sp.Person_No, sp.Person_Name, ISNULL(sp.Dept_ID,0) AS Dept_ID, d.Dept_Name, sp.Card_No
  FROM dbo.KQ_Person p LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=p.Person_ID LEFT JOIN dbo.ST_Department d ON d.Dept_ID=sp.Dept_ID
 WHERE p.Class_No=@no ORDER BY p.Person_ID", SqlSession.P("@no", no)).Select(r => new
                {
                    personId = Att.Int(r["Person_ID"]), personNo = r["Person_No"] == null ? string.Empty : Att.Str(r["Person_No"]),
                    personName = r["Person_Name"] == null ? string.Empty : Att.Str(r["Person_Name"]), deptId = Att.Int(r["Dept_ID"]),
                    deptName = r["Dept_Name"] == null ? string.Empty : Att.Str(r["Dept_Name"]), cardNo = r["Card_No"] == null ? string.Empty : Att.Str(r["Card_No"]),
                    classNo = Att.Str(r["Class_No"]), className = names.ContainsKey(Att.Str(r["Class_No"])) ? names[Att.Str(r["Class_No"])] : string.Empty,
                    worktimeMode = Att.NInt(r["Worktime_Mode"]), overtimeMode = Att.NInt(r["Overtime_Mode"]), restMode = Att.NInt(r["Rest_Mode"]),
                    restDays = r["Rest_Days"] == null ? string.Empty : Att.Str(r["Rest_Days"]), personState = Att.Int(r["Person_State"]),
                    stateText = Att.Int(r["Person_State"]) == 0 ? "正常" : "停用",
                }).Where(x => Att.InScope(x.deptId, allowed, unrestricted)).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                if (kw.Length > 0)
                    rows = rows.Where(x => (x.personNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (x.personName ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (x.cardNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                return AttResult.Success(new
                {
                    classNo = no, className = Att.Str(info["name"]), classType = Att.Str(info["type"]),
                    items = rows.Skip((page - 1) * pageSize).Take(pageSize).ToList(), total = rows.Count, page = page, pageSize = pageSize,
                });
            }
        }

        /* ==================== 按班次安排 ==================== */

        private static AttResult PreviewAssignInternal(string classNo, List<int> personIds, string userNo, out string className, out List<PersonLite> eligible, out List<PersonLite> unchanged, out List<PersonLite> skipped, out List<PersonLite> outOfScope)
        {
            className = null; eligible = new List<PersonLite>(); unchanged = new List<PersonLite>(); skipped = new List<PersonLite>(); outOfScope = new List<PersonLite>();
            using (var db = SqlAccess.Open())
            {
                var no = (classNo ?? string.Empty).Trim().ToUpperInvariant();
                if (no.Length == 0) return AttResult.Fail(400, "40001", "请选择要安排的班次");
                string err;
                var info = ClassInfo(db, no, out err);
                if (info == null) return AttResult.Fail(409, Att.CodeShift, err);
                className = Att.Str(info["name"]);
                if (personIds.Count == 0) return AttResult.Fail(400, "40001", "请至少勾选一名人员");
                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                var byId = LoadPersons(db, personIds).ToDictionary(p => p.PersonId);
                var items = new List<object>();
                foreach (var id in personIds)
                {
                    PersonLite p;
                    if (!byId.TryGetValue(id, out p) || p.PersonState != 0) { skipped.Add(p ?? new PersonLite { PersonId = id }); items.Add(new { personId = id, personName = p == null ? "" : p.PersonName, action = "skipped", message = p == null ? "人员不存在" : "已停用，跳过" }); continue; }
                    if (!Att.InScope(p.DeptId, allowed, unrestricted)) { outOfScope.Add(p); items.Add(new { personId = id, personNo = p.PersonNo, personName = p.PersonName, deptName = p.DeptName, action = "outOfScope", message = "超出数据范围" }); continue; }
                    if (string.Equals(p.ClassNo ?? string.Empty, no, StringComparison.OrdinalIgnoreCase)) { unchanged.Add(p); items.Add(new { personId = id, personNo = p.PersonNo, personName = p.PersonName, deptName = p.DeptName, currentClassNo = p.ClassNo, action = "unchanged", message = "班次相同，无需变更" }); continue; }
                    eligible.Add(p); items.Add(new { personId = id, personNo = p.PersonNo, personName = p.PersonName, deptName = p.DeptName, currentClassNo = p.ClassNo ?? string.Empty, action = "change", message = "将变更" });
                }
                return AttResult.Success(new
                {
                    classNo = no, className = className, requestCount = personIds.Count, willChange = eligible.Count, unchanged = unchanged.Count,
                    skipped = skipped.Count, outOfScope = outOfScope.Count, items = items,
                });
            }
        }

        public static AttResult AssignPreview(AttAssignRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var ids = (req.PersonIds ?? new List<int>()).Distinct().ToList();
            string className; List<PersonLite> eligible, unchanged, skipped, outOfScope;
            return PreviewAssignInternal(req.ClassNo, ids, userNo, out className, out eligible, out unchanged, out skipped, out outOfScope);
        }

        public static AttResult Assign(AttAssignRequest req, string accountCode, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var ids = (req.PersonIds ?? new List<int>()).Distinct().ToList();
            if (ids.Count == 0) return AttResult.Fail(400, "40001", "请至少勾选一名人员");
            if (ids.Count > 20000) return AttResult.Fail(409, Att.CodeSchedule, "单作业最多 20000 人（当前 " + ids.Count + " 人），请缩小范围");

            using (var db = SqlAccess.Open())
            {
                var no = (req.ClassNo ?? string.Empty).Trim().ToUpperInvariant();
                string err;
                var info = ClassInfo(db, no, out err);
                if (info == null) return AttResult.Fail(409, Att.CodeShift, err);
                var className = Att.Str(info["name"]);
                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                // 越范围人员直接拒绝，避免误排
                var allPersons = LoadPersons(db, ids);
                var outScope = allPersons.Where(p => !Att.InScope(p.DeptId, allowed, unrestricted)).ToList();
                if (outScope.Count > 0) return AttResult.Fail(403, Att.CodeOutOfScope, "所选人员中有 " + outScope.Count + " 人超出您的数据范围，不能安排班次");

                var asyncMode = ids.Count > Threshold(db);
                if (!Att.TryAppLock(db, LockJob, 5000)) return AttResult.Fail(409, Att.CodeSchedule, "排班作业正在创建，请稍后重试");
                try
                {
                    long jobId;
                    db.Begin();
                    try
                    {
                        var active = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqScheduleJob WHERE Account_Code=@ac AND Status IN (0,1)", SqlSession.P("@ac", accountCode));
                        if (active > 0)
                        {
                            db.Rollback();
                            var activeId = db.Scalar("SELECT TOP 1 Job_ID FROM dbo.BS_KqScheduleJob WHERE Account_Code=@ac AND Status IN (0,1) ORDER BY Job_ID DESC", SqlSession.P("@ac", accountCode));
                            return AttResult.Fail(409, Att.CodeSchedule, "当前账套已有进行中的排班作业（作业号 " + Att.Str(activeId) + "），请等待完成或取消后再发起", new { activeJobId = Att.NInt(activeId) });
                        }
                        var scope = "按班次安排：" + className + "[" + no + "]，共 " + ids.Count + " 人";
                        jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqScheduleJob(Job_Type, Account_Code, Start_Date, Class_No, Scope_Desc, Total, Done, Failed, Status, Operator, Create_Time, Message)
VALUES (1, @ac, NULL, @no, @scope, @total, 0, 0, @status, @u, GETDATE(), @msg); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                            SqlSession.P("@ac", accountCode), SqlSession.P("@no", no), SqlSession.P("@scope", Att.Cut(scope, 200)), SqlSession.P("@total", ids.Count),
                            SqlSession.P("@status", asyncMode ? 0 : 1), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@msg", asyncMode ? "排队中，等待后台处理" : "同步执行中")), CultureInfo.InvariantCulture);

                        if (asyncMode)
                        {
                            foreach (var id in ids)
                            {
                                db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 0, @m)",
                                    SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no), SqlSession.P("@m", Pending));
                            }
                            db.Commit();
                            return AttResult.Success(new
                            {
                                jobId = jobId, async = true, status = 0, statusText = StatusText(0), total = ids.Count, done = 0, failed = 0,
                                threshold = Threshold(db), message = "人数超过 " + Threshold(db) + " 人，已转为异步作业，后台按每批 100 人处理，请轮询进度",
                            }, null, "已创建异步排班作业");
                        }

                        // 同步路径：逐人处理；停用/不存在记失败明细，其余不影响提交
                        var byId = allPersons.ToDictionary(p => p.PersonId);
                        var changed = 0; var unchangedCount = 0; var failed = 0; var done = 0;
                        foreach (var id in ids)
                        {
                            PersonLite p;
                            if (!byId.TryGetValue(id, out p)) { failed++; db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 1, '人员不存在')", SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no)); continue; }
                            if (p.PersonState != 0) { failed++; db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 1, '人员已停用，跳过')", SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no)); continue; }
                            if (string.Equals(p.ClassNo ?? string.Empty, no, StringComparison.OrdinalIgnoreCase))
                            {
                                unchangedCount++; done++;
                                db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 0, '班次相同，无需变更')", SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no));
                                continue;
                            }
                            var affected = db.Exec("UPDATE dbo.KQ_Person SET Class_No=@c, User_No=@u, Update_Date=GETDATE() WHERE Person_ID=@p AND Person_State=0",
                                SqlSession.P("@c", no), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@p", id));
                            if (affected != 1) { failed++; db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 1, '人员状态已变化，跳过')", SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no)); continue; }
                            Att.PersonLog(db, id, 4, "Class_No", "Class_No=" + (p.ClassNo ?? string.Empty), "Class_No=" + no, userNo, "按班次安排（作业 " + jobId + "）");
                            changed++; done++;
                            db.Exec("INSERT INTO dbo.BS_KqScheduleJobItem(Job_ID, Person_ID, Worktime_Date, Class_No, Result, Message) VALUES (@j, @p, NULL, @c, 0, '已变更')", SqlSession.P("@j", jobId), SqlSession.P("@p", id), SqlSession.P("@c", no));
                        }
                        var finalStatus = failed > 0 ? 3 : 2;
                        var finalMsg = "同步完成：变更 " + changed + " 人，无变化 " + unchangedCount + " 人，失败/跳过 " + failed + " 人";
                        db.Exec("UPDATE dbo.BS_KqScheduleJob SET Done=@d, Failed=@f, Status=@s, Finish_Time=GETDATE(), Message=@m WHERE Job_ID=@j",
                            SqlSession.P("@d", done), SqlSession.P("@f", failed), SqlSession.P("@s", finalStatus), SqlSession.P("@m", Att.Cut(finalMsg, 400)), SqlSession.P("@j", jobId));
                        Att.Audit(db, userNo, "schedule", "assign", "BS_KqScheduleJob", jobId.ToString(CultureInfo.InvariantCulture), null,
                            "classNo=" + no + ";total=" + ids.Count + ";changed=" + changed + ";unchanged=" + unchangedCount + ";failed=" + failed, finalMsg);
                        db.Commit();
                        return AttResult.Success(new
                        {
                            jobId = jobId, async = false, status = finalStatus, statusText = StatusText(finalStatus), total = ids.Count, done = done, failed = failed,
                            changed = changed, unchanged = unchangedCount, skipped = failed, message = finalMsg,
                        }, null, "按班次安排完成");
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockJob);
                }
            }
        }

        /* ==================== 后台作业处理（供宿主轮询调用） ==================== */

        /// <summary>处理一个待执行/超时的排班作业：按 100 人分片、每片独立事务提交，可取消。无作业返回 false。</summary>
        public static bool ProcessPendingJobs()
        {
            using (var db = SqlAccess.Open())
            {
                if (!Att.TryAppLock(db, LockWorker, 0)) return false;
                try
                {
                    var job = MapJob(db.QuerySingleRow(@"SELECT TOP 1 * FROM dbo.BS_KqScheduleJob
 WHERE Job_Type=1 AND (Status=0 OR (Status=1 AND Create_Time < DATEADD(MINUTE,-10,GETDATE()))) ORDER BY Job_ID"));
                    if (job == null) return false;
                    db.Exec("UPDATE dbo.BS_KqScheduleJob SET Status=1, Message=CASE WHEN Status=0 THEN '后台处理中' ELSE Message END WHERE Job_ID=@j AND Status IN (0,1)", SqlSession.P("@j", job.JobId));
                    ProcessJobChunks(db, job.JobId);
                    return true;
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockWorker);
                }
            }
        }

        private static void ProcessJobChunks(SqlSession db, long jobId)
        {
            for (var guard = 0; guard < 1000; guard++)
            {
                var more = false;
                db.Begin();
                try
                {
                    var job = MapJob(db.QuerySingleRow("SELECT * FROM dbo.BS_KqScheduleJob WITH (UPDLOCK, ROWLOCK) WHERE Job_ID=@j", SqlSession.P("@j", jobId)));
                    if (job == null) { db.Rollback(); return; }
                    if (job.Status == 4) { db.Commit(); return; }
                    var items = db.QueryRows(@"SELECT TOP 100 ID_KEY, Person_ID, Class_No FROM dbo.BS_KqScheduleJobItem WITH (UPDLOCK, ROWLOCK)
 WHERE Job_ID=@j AND Message=@p ORDER BY ID_KEY", SqlSession.P("@j", jobId), SqlSession.P("@p", Pending));
                    if (items.Count == 0)
                    {
                        var failedTotal = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqScheduleJobItem WHERE Job_ID=@j AND Result=1", SqlSession.P("@j", jobId));
                        var pendingLeft = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqScheduleJobItem WHERE Job_ID=@j AND Message=@p", SqlSession.P("@j", jobId), SqlSession.P("@p", Pending));
                        if (pendingLeft > 0) more = true;
                        else
                        {
                            var status = failedTotal > 0 ? 3 : 2;
                            var msg = "后台作业完成：共 " + job.Total + " 人，成功 " + (job.Total - failedTotal) + " 人，失败/跳过 " + failedTotal + " 人";
                            db.Exec("UPDATE dbo.BS_KqScheduleJob SET Status=@s, Failed=@f, Finish_Time=GETDATE(), Message=@m WHERE Job_ID=@j",
                                SqlSession.P("@s", status), SqlSession.P("@f", failedTotal), SqlSession.P("@m", Att.Cut(msg, 400)), SqlSession.P("@j", jobId));
                            db.Commit();
                            return;
                        }
                    }
                    var doneInc = 0; var failInc = 0; var changedInc = 0;
                    foreach (var it in items)
                    {
                        var itemId = Convert.ToInt64(it["ID_KEY"], CultureInfo.InvariantCulture);
                        var personId = Att.Int(it["Person_ID"]);
                        var target = Att.Str(it["Class_No"]);
                        var pRow = db.QuerySingleRow("SELECT Person_ID, Class_No, Person_State FROM dbo.KQ_Person WITH (UPDLOCK, ROWLOCK) WHERE Person_ID=@p", SqlSession.P("@p", personId));
                        if (pRow == null || Att.Int(pRow["Person_State"]) != 0)
                        {
                            db.Exec("UPDATE dbo.BS_KqScheduleJobItem SET Result=1, Message=@m WHERE ID_KEY=@id", SqlSession.P("@m", pRow == null ? "人员不存在" : "人员已停用，跳过"), SqlSession.P("@id", itemId));
                            failInc++; doneInc++;
                            continue;
                        }
                        var current = pRow["Class_No"] == null ? string.Empty : Att.Str(pRow["Class_No"]);
                        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                        {
                            db.Exec("UPDATE dbo.BS_KqScheduleJobItem SET Result=0, Message='班次相同，无需变更' WHERE ID_KEY=@id", SqlSession.P("@id", itemId));
                            doneInc++;
                            continue;
                        }
                        var affected = db.Exec("UPDATE dbo.KQ_Person SET Class_No=@c, User_No=@u, Update_Date=GETDATE() WHERE Person_ID=@p AND Person_State=0",
                            SqlSession.P("@c", target), SqlSession.P("@u", Att.Cut(job.Operator ?? string.Empty, 20)), SqlSession.P("@p", personId));
                        if (affected != 1)
                        {
                            db.Exec("UPDATE dbo.BS_KqScheduleJobItem SET Result=1, Message='人员状态已变化，跳过' WHERE ID_KEY=@id", SqlSession.P("@id", itemId));
                            failInc++;
                        }
                        else
                        {
                            Att.PersonLog(db, personId, 4, "Class_No", "Class_No=" + current, "Class_No=" + target, job.Operator ?? string.Empty, "按班次安排（作业 " + jobId + "）");
                            db.Exec("UPDATE dbo.BS_KqScheduleJobItem SET Result=0, Message='已变更' WHERE ID_KEY=@id", SqlSession.P("@id", itemId));
                            changedInc++;
                        }
                        doneInc++;
                    }
                    db.Exec("UPDATE dbo.BS_KqScheduleJob SET Done=Done+@d, Failed=Failed+@f, Message=@m WHERE Job_ID=@j",
                        SqlSession.P("@d", doneInc), SqlSession.P("@f", failInc),
                        SqlSession.P("@m", Att.Cut("后台处理中：已处理 " + (job.Done + doneInc) + "/" + job.Total + " 人，已变更 " + changedInc + " 人", 400)), SqlSession.P("@j", jobId));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                if (!more) { /* 继续下一轮，直到没有 PENDING 项 */ }
            }
        }

        /* ==================== 31 天日历排班 ==================== */

        private static bool TryParseWindow(string startDate, out DateTime start, out DateTime end, out string error)
        {
            start = DateTime.MinValue; end = DateTime.MinValue; error = null;
            if (!Att.IsDate((startDate ?? string.Empty).Trim(), out start)) { error = "起始日期必填，格式 yyyy-MM-dd"; return false; }
            end = start.AddDays(30);
            return true;
        }

        private static bool WindowInAccount(DateTime start, DateTime end, AttAccountCtx account, out string error)
        {
            error = null;
            if (account != null && !string.IsNullOrEmpty(account.DateBgn) && start < DateTime.ParseExact(account.DateBgn, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            {
                error = "排班窗口起始日期 " + Att.DateText(start) + " 早于当前账套起始日期 " + account.DateBgn + "，不能排到账套区间之外";
                return false;
            }
            if (account != null && !string.IsNullOrEmpty(account.DateEnd) && end > DateTime.ParseExact(account.DateEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            {
                error = "排班窗口结束日期 " + Att.DateText(end) + " 晚于当前账套终止日期 " + account.DateEnd + "，不能排到账套区间之外";
                return false;
            }
            return true;
        }

        private static AttResult NormalizeCalendar(SqlSession db, AttCalendarRequest req, DateTime start, DateTime end, out Dictionary<string, string> cells, out Dictionary<string, string> classNames)
        {
            cells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            classNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rawList = req.Entries ?? req.Cells ?? new List<AttCalendarEntry>();
            foreach (var raw in rawList)
            {
                if (raw == null) continue;
                var dateText = (raw.WorktimeDate ?? raw.Date ?? string.Empty).Trim();
                DateTime d;
                if (!Att.IsDate(dateText, out d)) return AttResult.Fail(400, "40001", "日历行日期非法：" + dateText);
                if (d < start || d > end) return AttResult.Fail(400, "40001", "日期 " + dateText + " 不在 " + Att.DateText(start) + " 起 31 天窗口内");
                var cno = (raw.DayClassNo ?? raw.ClassNo ?? string.Empty).Trim().ToUpperInvariant();
                if (cno.Length == 0) { cells.Remove(dateText); continue; }
                var exists = db.QuerySingleRow("SELECT Class_No, Class_Name FROM dbo.KQ_Class WHERE Class_No=@no", SqlSession.P("@no", cno));
                if (exists == null) return AttResult.Fail(409, Att.CodeShift, "日期 " + dateText + " 指定的班次[" + cno + "]不存在或不是正常班次（日历排班只能选择正常班次）");
                cells[dateText] = cno;
                classNames[cno] = Att.Str(exists["Class_Name"]);
            }
            return null;
        }

        private class CalendarDiffResult
        {
            public int Added { get; set; }
            public int Updated { get; set; }
            public int Removed { get; set; }
            public int Unchanged { get; set; }
            public int ExistingCount { get; set; }
            public int FinalCount { get; set; }
            public List<string> AddedDates { get; set; }
            public List<string> UpdatedDates { get; set; }
            public List<string> RemovedDates { get; set; }
            public List<string> UnchangedDates { get; set; }
        }

        private static CalendarDiffResult CalendarDiff(SqlSession db, string classNo, DateTime start, DateTime end, Dictionary<string, string> cells)
        {
            var existing = db.QueryRows("SELECT Worktime_Date, Day_ClassNo FROM dbo.KQ_DefineClassSub WHERE Class_No=@no AND Worktime_Date >= @s AND Worktime_Date <= @e",
                SqlSession.P("@no", classNo), SqlSession.P("@s", Att.DateText(start)), SqlSession.P("@e", Att.DateText(end)))
                .ToDictionary(r => Att.Str(r["Worktime_Date"]), r => r["Day_ClassNo"] == null ? string.Empty : Att.Str(r["Day_ClassNo"]), StringComparer.OrdinalIgnoreCase);
            var added = new List<string>(); var updated = new List<string>(); var removed = new List<string>(); var unchanged = new List<string>();
            foreach (var kv in cells)
            {
                string old;
                if (!existing.TryGetValue(kv.Key, out old)) added.Add(kv.Key);
                else if (!string.Equals(old ?? string.Empty, kv.Value, StringComparison.OrdinalIgnoreCase)) updated.Add(kv.Key);
                else unchanged.Add(kv.Key);
            }
            foreach (var kv in existing)
            {
                if (string.IsNullOrEmpty(kv.Value)) continue;
                if (!cells.ContainsKey(kv.Key)) removed.Add(kv.Key);
            }
            return new CalendarDiffResult
            {
                Added = added.Count, Updated = updated.Count, Removed = removed.Count, Unchanged = unchanged.Count,
                AddedDates = added.OrderBy(x => x).ToList(), UpdatedDates = updated.OrderBy(x => x).ToList(),
                RemovedDates = removed.OrderBy(x => x).ToList(), UnchangedDates = unchanged.OrderBy(x => x).ToList(),
                ExistingCount = existing.Keys.Count, FinalCount = cells.Count,
            };
        }

        public static AttResult Calendar(string classNo, string startDate)
        {
            using (var db = SqlAccess.Open())
            {
                var no = (classNo ?? string.Empty).Trim().ToUpperInvariant();
                if (no.Length == 0) return AttResult.Fail(400, "40001", "classNo 不能为空");
                string err;
                var info = ClassInfo(db, no, out err);
                if (info == null) return AttResult.Fail(409, Att.CodeShift, err);
                if (Att.Str(info["type"]) != "D") return AttResult.Fail(409, Att.CodeShift, "日历排班只适用于自定义班次（D 类），班次[" + no + "]为" + Att.Str(info["type"]) + "类");
                DateTime start, end;
                if (!TryParseWindow(startDate, out start, out end, out err)) return AttResult.Fail(400, "40001", err);
                var rows = db.QueryRows("SELECT Worktime_Date, Day_ClassNo, OfWeek FROM dbo.KQ_DefineClassSub WHERE Class_No=@no AND Worktime_Date >= @s AND Worktime_Date <= @e ORDER BY Worktime_Date",
                    SqlSession.P("@no", no), SqlSession.P("@s", Att.DateText(start)), SqlSession.P("@e", Att.DateText(end)))
                    .ToDictionary(r => Att.Str(r["Worktime_Date"]), r => r, StringComparer.OrdinalIgnoreCase);
                var names = ClassNameMap(db, rows.Values.Where(r => r["Day_ClassNo"] != null).Select(r => Att.Str(r["Day_ClassNo"])));
                var items = new List<object>();
                for (var i = 0; i < 31; i++)
                {
                    var d = start.AddDays(i);
                    var key = Att.DateText(d);
                    Dictionary<string, object> row;
                    var has = rows.TryGetValue(key, out row) && row["Day_ClassNo"] != null && Att.Str(row["Day_ClassNo"]).Length > 0;
                    var dayClassNo = has ? Att.Str(row["Day_ClassNo"]) : null;
                    items.Add(new
                    {
                        worktimeDate = key, date = key, weekday = ((int)d.DayOfWeek) == 0 ? "周日" : "周" + new[] { "", "一", "二", "三", "四", "五", "六" }[(int)d.DayOfWeek],
                        ofWeek = ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture), dayClassNo = dayClassNo,
                        className = dayClassNo != null && names.ContainsKey(dayClassNo) ? names[dayClassNo] : string.Empty, isSet = dayClassNo != null,
                    });
                }
                var normals = db.QueryRows("SELECT Class_No, Class_Name FROM dbo.KQ_Class ORDER BY Class_No")
                    .Select(r => new { classNo = Att.Str(r["Class_No"]), className = Att.Str(r["Class_Name"]) }).ToList();
                var assignedRaw = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='Is_SaturdayOrSunday' ORDER BY Param_ID DESC");
                return AttResult.Success(new
                {
                    classNo = no, className = Att.Str(info["name"]), startDate = Att.DateText(start), endDate = Att.DateText(end), days = 31,
                    items = items, normalClasses = normals, assignedCount = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Person WHERE Class_No=@no AND Person_State=0", SqlSession.P("@no", no)),
                    isSaturdayOrSunday = assignedRaw != null && Att.Bool(assignedRaw, false), hasData = rows.Count > 0,
                });
            }
        }

        private static AttResult ValidateCalendarCommon(SqlSession db, AttCalendarRequest req, AttAccountCtx account, out DateTime start, out DateTime end, out string classNo, out Dictionary<string, string> cells, out Dictionary<string, string> classNames)
        {
            start = DateTime.MinValue; end = DateTime.MinValue; classNo = null; cells = null; classNames = null;
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            classNo = (req.ClassNo ?? string.Empty).Trim().ToUpperInvariant();
            if (classNo.Length == 0) return AttResult.Fail(400, "40001", "请选择自定义班次");
            string err;
            var info = ClassInfo(db, classNo, out err);
            if (info == null) return AttResult.Fail(409, Att.CodeShift, err);
            if (Att.Str(info["type"]) != "D") return AttResult.Fail(409, Att.CodeShift, "日历排班只适用于自定义班次（D 类）");
            if (!TryParseWindow(req.StartDate, out start, out end, out err)) return AttResult.Fail(400, "40001", err);
            if (!WindowInAccount(start, end, account, out err)) return AttResult.Fail(400, "40002", err);
            return NormalizeCalendar(db, req, start, end, out cells, out classNames);
        }

        public static AttResult CalendarPreview(AttCalendarRequest req, string accountCode, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var acct = db.QuerySingle<AttAccountCtx>("SELECT ID_KEY AS IdKey, Account_Code AS AccountCode, Account_Name AS AccountName, Account_Flag AS AccountFlag, Date_Bgn AS DateBgn, Date_End AS DateEnd FROM dbo.KQ_Account WHERE Account_Code=@c", SqlSession.P("@c", accountCode));
                DateTime start, end; string classNo; Dictionary<string, string> cells, names;
                var inv = ValidateCalendarCommon(db, req, acct, out start, out end, out classNo, out cells, out names);
                if (inv != null) return inv;
                var diff = CalendarDiff(db, classNo, start, end, cells);
                var affected = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Person WHERE Class_No=@no AND Person_State=0", SqlSession.P("@no", classNo));
                return AttResult.Success(new
                {
                    classNo = classNo, startDate = Att.DateText(start), endDate = Att.DateText(end), cells = cells.Count,
                    affectedPersons = affected, added = diff.Added, updated = diff.Updated, removed = diff.Removed, unchanged = diff.Unchanged,
                    addedDates = diff.AddedDates, updatedDates = diff.UpdatedDates, removedDates = diff.RemovedDates,
                    isSaturdayOrSunday = req.IsSaturdayOrSunday,
                    warning = "保存后，本窗口内未设置的日期记录将被删除；与 CS 的 KQ_pd_UpdateDefineClass 窗口语义一致",
                });
            }
        }

        public static AttResult SaveCalendar(AttCalendarRequest req, string accountCode, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var acct = db.QuerySingle<AttAccountCtx>("SELECT ID_KEY AS IdKey, Account_Code AS AccountCode, Account_Name AS AccountName, Account_Flag AS AccountFlag, Date_Bgn AS DateBgn, Date_End AS DateEnd FROM dbo.KQ_Account WHERE Account_Code=@c", SqlSession.P("@c", accountCode));
                DateTime start, end; string classNo; Dictionary<string, string> cells, names;
                var inv = ValidateCalendarCommon(db, req, acct, out start, out end, out classNo, out cells, out names);
                if (inv != null) return inv;
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c AND Account_Flag=0", SqlSession.P("@c", accountCode)) == 0)
                    return AttResult.Fail(409, Att.CodeAccountState, "当前账套不是未结转状态，不能排班");

                if (!Att.TryAppLock(db, LockJob, 5000)) return AttResult.Fail(409, Att.CodeSchedule, "排班作业正在创建，请稍后重试");
                try
                {
                    db.Begin();
                    try
                    {
                        var active = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqScheduleJob WHERE Account_Code=@ac AND Status IN (0,1)", SqlSession.P("@ac", accountCode));
                        if (active > 0)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeSchedule, "当前账套已有进行中的排班作业，请等待完成或取消后再保存日历排班");
                        }
                        // 锁内再次确认账套仍为活动状态
                        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Account WHERE Account_Code=@c AND Account_Flag=0", SqlSession.P("@c", accountCode)) == 0)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeAccountState, "当前账套状态已变化，不能排班");
                        }
                        var before = CalendarDiff(db, classNo, start, end, cells);
                        // 按 CS 窗口语义：先清空窗口内记录，再写入本次提交的非空日期；未设置日期即被删除
                        db.Exec("DELETE FROM dbo.KQ_DefineClassSub WHERE Class_No=@no AND Worktime_Date >= @s AND Worktime_Date <= @e",
                            SqlSession.P("@no", classNo), SqlSession.P("@s", Att.DateText(start)), SqlSession.P("@e", Att.DateText(end)));
                        foreach (var kv in cells.OrderBy(k => k.Key))
                        {
                            DateTime d;
                            Att.IsDate(kv.Key, out d);
                            db.Exec("INSERT INTO dbo.KQ_DefineClassSub(Class_No, Worktime_Date, OfWeek, Day_ClassNo) VALUES (@no, @d, @w, @c)",
                                SqlSession.P("@no", classNo), SqlSession.P("@d", kv.Key), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", kv.Value));
                        }
                        var actual = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_DefineClassSub WHERE Class_No=@no AND Worktime_Date >= @s AND Worktime_Date <= @e",
                            SqlSession.P("@no", classNo), SqlSession.P("@s", Att.DateText(start)), SqlSession.P("@e", Att.DateText(end)));
                        if (actual != cells.Count)
                            throw new InvalidOperationException("写入后日历记录数(" + actual + ")与预演(" + cells.Count + ")不一致，请人工核对");

                        if (req.IsSaturdayOrSunday.HasValue)
                        {
                            var val = req.IsSaturdayOrSunday.Value ? "1" : "0";
                            var pid = db.Scalar("SELECT TOP 1 Param_ID FROM dbo.KQ_SysParam WHERE Param_Code='Is_SaturdayOrSunday' ORDER BY Param_ID DESC");
                            if (pid != null)
                                db.Exec("UPDATE dbo.KQ_SysParam SET Param_Value=@v WHERE Param_ID=@id", SqlSession.P("@v", val), SqlSession.P("@id", Att.Int(pid)));
                            else
                                db.Exec("INSERT INTO dbo.KQ_SysParam(Param_Code, Param_Name, Param_Value) VALUES ('Is_SaturdayOrSunday', 'Is_SaturdayOrSunday', @v)", SqlSession.P("@v", val));
                        }

                        var affectedIds = db.QueryRows("SELECT Person_ID FROM dbo.KQ_Person WHERE Class_No=@no AND Person_State=0", SqlSession.P("@no", classNo)).Select(r => Att.Int(r["Person_ID"])).ToList();
                        var diff = before;
                        var oldSummary = "窗口 " + Att.DateText(start) + "~" + Att.DateText(end) + " 原有 " + diff.ExistingCount + " 条";
                        var newSummary = "保存 " + cells.Count + " 条（新增 " + diff.Added + "、修改 " + diff.Updated + "、删除 " + diff.Removed + "）";
                        foreach (var pid in affectedIds)
                            Att.PersonLog(db, pid, 4, "KQ_DefineClassSub", oldSummary, newSummary, userNo, "日历排班 " + classNo + "（窗口 " + Att.DateText(start) + " 起 31 天）");

                        var scope = "日历排班：" + classNo + "，窗口 " + Att.DateText(start) + "~" + Att.DateText(end) + "，影响 " + affectedIds.Count + " 人";
                        var jobId = Convert.ToInt64(db.Scalar(@"INSERT INTO dbo.BS_KqScheduleJob(Job_Type, Account_Code, Start_Date, Class_No, Scope_Desc, Total, Done, Failed, Status, Operator, Create_Time, Finish_Time, Message)
VALUES (2, @ac, @sd, @no, @scope, @total, @total, 0, 2, @u, GETDATE(), GETDATE(), @msg); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                            SqlSession.P("@ac", accountCode), SqlSession.P("@sd", Att.DateText(start)), SqlSession.P("@no", classNo), SqlSession.P("@scope", Att.Cut(scope, 200)),
                            SqlSession.P("@total", affectedIds.Count), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@msg", Att.Cut(newSummary, 400))), CultureInfo.InvariantCulture);
                        Att.Audit(db, userNo, "schedule", "calendar", "BS_KqScheduleJob", jobId.ToString(CultureInfo.InvariantCulture),
                            oldSummary, newSummary + "，Is_SaturdayOrSunday=" + (req.IsSaturdayOrSunday.HasValue ? (req.IsSaturdayOrSunday.Value ? "1" : "0") : "未提交") + "，影响 " + affectedIds.Count + " 人",
                            "保存日历排班 " + classNo + " 窗口 " + Att.DateText(start) + " 起 31 天");
                        db.Commit();
                        return AttResult.Success(new
                        {
                            jobId = jobId, async = false, status = 2, statusText = StatusText(2), total = affectedIds.Count, done = affectedIds.Count, failed = 0,
                            added = diff.Added, updated = diff.Updated, removed = diff.Removed, unchanged = diff.Unchanged,
                            affectedPersons = affectedIds.Count, cells = cells.Count, isSaturdayOrSunday = req.IsSaturdayOrSunday, message = "日历排班已保存：" + newSummary,
                        }, null, "日历排班已保存");
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockJob);
                }
            }
        }

        /* ==================== 作业进度 / 取消 ==================== */

        public static AttResult GetJob(long jobId, string accountCode)
        {
            using (var db = SqlAccess.Open())
            {
                var job = LoadJob(db, jobId);
                if (job == null) return AttResult.Fail(404, "40401", "排班作业不存在");
                if (!string.Equals(job.AccountCode, accountCode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeAccountState, "该排班作业不属于当前账套，请切换账套后查看");
                var pending = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqScheduleJobItem WHERE Job_ID=@j AND Message=@p", SqlSession.P("@j", jobId), SqlSession.P("@p", Pending));
                var rows = db.QueryRows(@"
SELECT i.ID_KEY, i.Person_ID, i.Worktime_Date, i.Class_No, i.Result, i.Message, sp.Person_No, sp.Person_Name
  FROM dbo.BS_KqScheduleJobItem i LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=i.Person_ID
 WHERE i.Job_ID=@j AND i.Message<>@p ORDER BY i.Result DESC, i.ID_KEY", SqlSession.P("@j", jobId), SqlSession.P("@p", Pending));
                var items = rows.Take(500).Select(r => new
                {
                    idKey = Convert.ToInt64(r["ID_KEY"], CultureInfo.InvariantCulture), personId = Att.Int(r["Person_ID"]),
                    personNo = r["Person_No"] == null ? string.Empty : Att.Str(r["Person_No"]), personName = r["Person_Name"] == null ? string.Empty : Att.Str(r["Person_Name"]),
                    worktimeDate = r["Worktime_Date"] == null ? null : Att.Str(r["Worktime_Date"]), classNo = r["Class_No"] == null ? null : Att.Str(r["Class_No"]),
                    result = Att.Int(r["Result"]), resultText = Att.Int(r["Result"]) == 0 ? "成功" : "失败", message = r["Message"] == null ? null : Att.Str(r["Message"]),
                }).ToList();
                return AttResult.Success(new
                {
                    jobId = job.JobId, jobType = job.JobType, jobTypeText = job.JobType == 1 ? "按班次安排" : job.JobType == 2 ? "日历排班" : "批量改资料",
                    accountCode = job.AccountCode, startDate = job.StartDate, classNo = job.ClassNo, scopeDesc = job.ScopeDesc,
                    total = job.Total, done = job.Done, failed = job.Failed, pending = pending, processed = job.Done,
                    progress = job.Total <= 0 ? 100 : (int)Math.Min(100, Math.Round(100.0 * job.Done / job.Total)),
                    status = job.Status, statusText = StatusText(job.Status), @operator = job.Operator,
                    createTime = DateText(job.CreateTime), finishTime = DateText(job.FinishTime), message = job.Message,
                    items = items, itemsTruncated = rows.Count > items.Count,
                    failedItems = items.Where(x => x.result == 1).ToList(),
                });
            }
        }

        public static AttResult CancelJob(long jobId, string accountCode, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var job = LoadJob(db, jobId);
                if (job == null) return AttResult.Fail(404, "40401", "排班作业不存在");
                if (!string.Equals(job.AccountCode, accountCode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeAccountState, "该排班作业不属于当前账套");
                if (job.Status != 0 && job.Status != 1)
                    return AttResult.Fail(409, Att.CodeSchedule, "仅排队中或运行中的作业可以取消（当前状态：" + StatusText(job.Status) + "）");
                var affected = db.Exec("UPDATE dbo.BS_KqScheduleJob SET Status=4, Finish_Time=GETDATE(), Message=@m WHERE Job_ID=@j AND Status IN (0,1)",
                    SqlSession.P("@m", Att.Cut((job.Message ?? string.Empty) + "；已由 " + userNo + " 取消，已提交分片保留、未执行分片丢弃", 400)), SqlSession.P("@j", jobId));
                if (affected != 1) return AttResult.Fail(409, Att.CodeSchedule, "作业状态已变化，请刷新后重试");
                Att.Audit(db, userNo, "schedule", "cancel", "BS_KqScheduleJob", jobId.ToString(CultureInfo.InvariantCulture),
                    job.Status + " done=" + job.Done + " failed=" + job.Failed, "4 cancelled", "取消排班作业");
                return AttResult.Success(afterCancel(db, jobId));
            }
        }

        private static object afterCancel(SqlSession db, long jobId)
        {
            var j = LoadJob(db, jobId);
            return new { jobId = j.JobId, status = j.Status, statusText = StatusText(j.Status), done = j.Done, failed = j.Failed, total = j.Total, finishTime = DateText(j.FinishTime), message = j.Message };
        }
    }
}

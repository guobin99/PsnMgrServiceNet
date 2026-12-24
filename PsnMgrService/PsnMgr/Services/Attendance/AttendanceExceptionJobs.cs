using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Data.SqlClient;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>异常处理批量作业：BS_KqBatchJob / BS_KqBatchJobItem 的创建、进度、取消与后台分片执行。</summary>
    public static class AttendanceExceptionJobs
    {
        private const string LockWorker = "KQ.Exception.Worker";

        public static string JobTypeText(int type)
        {
            switch (type)
            {
                case 1: return "批量请假";
                case 2: return "批量班次调整";
                case 3: return "批量调休补班";
                case 4: return "批量加班登记";
                case 5: return "批量增补刷卡";
                case 6: return "批量补出勤补加班";
                default: return "批量登记";
            }
        }

        public static string JobStatusText(int status)
        {
            switch (status)
            {
                case 0: return "排队中";
                case 1: return "运行中";
                case 2: return "成功";
                case 3: return "部分失败";
                case 4: return "已取消";
                default: return "未知";
            }
        }

        public static string ItemResultText(int result)
        {
            switch (result)
            {
                case 0: return "成功";
                case 1: return "跳过";
                case 2: return "失败";
                case 3: return "待处理";
                default: return "未知";
            }
        }

        public static long CreateJob(SqlSession db, int jobType, string accountCode, string startDate, string endDate, string classNo, string kindNo,
            string paramDesc, int total, string operatorNo, string message, int status)
        {
            var id = db.Scalar(@"INSERT INTO dbo.BS_KqBatchJob(Job_Type, Account_Code, Start_Date, End_Date, Class_No, Kind_No, Param_Desc, Total, Done, Failed, Status, Operator, Create_Time, Message)
VALUES (@t, @a, @s, @e, @c, @k, @p, @total, 0, 0, @st, @u, GETDATE(), @m); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                SqlSession.P("@t", jobType), SqlSession.P("@a", Att.Cut(accountCode, 10)), SqlSession.P("@s", startDate), SqlSession.P("@e", endDate),
                SqlSession.P("@c", string.IsNullOrEmpty(classNo) ? null : classNo), SqlSession.P("@k", string.IsNullOrEmpty(kindNo) ? null : kindNo),
                SqlSession.P("@p", Att.Cut(paramDesc, 300)), SqlSession.P("@total", total), SqlSession.P("@st", status),
                SqlSession.P("@u", Att.Cut(operatorNo ?? string.Empty, 20)), SqlSession.P("@m", Att.Cut(message, 400)));
            return Convert.ToInt64(id, CultureInfo.InvariantCulture);
        }

        public static long AddItem(SqlSession db, long jobId, int personId, string workDate, string message, int result, int targetId = 0)
        {
            var id = db.Scalar(@"INSERT INTO dbo.BS_KqBatchJobItem(Job_ID, Person_ID, WorkDate, Target_ID, Result, Message)
VALUES (@j, @p, @d, @t, @r, @m); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                SqlSession.P("@j", jobId), SqlSession.P("@p", personId), SqlSession.P("@d", string.IsNullOrEmpty(workDate) ? null : Att.Cut(workDate, 10)),
                SqlSession.P("@t", targetId <= 0 ? (object)DBNull.Value : targetId), SqlSession.P("@r", result), SqlSession.P("@m", Att.Cut(message, 200)));
            return Convert.ToInt64(id, CultureInfo.InvariantCulture);
        }

        public class JobItem
        {
            public int PersonId;
            public string Date;
            public string Message;
            public int Result;
            public int TargetId;
        }

        /// <summary>批量写入作业明细：每 100 条一次多值 INSERT，避免远程 SQL Server 逐条往返导致请求超时。</summary>
        public static void AddItems(SqlSession db, long jobId, IEnumerable<JobItem> items)
        {
            if (items == null) return;
            const int chunk = 100;
            var batch = new List<JobItem>(chunk);
            foreach (var it in items)
            {
                batch.Add(it);
                if (batch.Count < chunk) continue;
                InsertItemChunk(db, jobId, batch);
                batch.Clear();
            }
            if (batch.Count > 0) InsertItemChunk(db, jobId, batch);
        }

        private static void InsertItemChunk(SqlSession db, long jobId, List<JobItem> batch)
        {
            var sb = new System.Text.StringBuilder("INSERT INTO dbo.BS_KqBatchJobItem(Job_ID, Person_ID, WorkDate, Target_ID, Result, Message) VALUES ");
            var ps = new List<SqlParameter>(batch.Count * 6 + 1) { SqlSession.P("@j", jobId) };
            for (var i = 0; i < batch.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var it = batch[i];
                sb.Append("(@j,@p").Append(i).Append(",@d").Append(i)
                  .Append(",@t").Append(i).Append(",@r").Append(i).Append(",@m").Append(i).Append(')');
                ps.Add(SqlSession.P("@p" + i, it.PersonId));
                ps.Add(SqlSession.P("@d" + i, string.IsNullOrEmpty(it.Date) ? null : Att.Cut(it.Date, 10)));
                ps.Add(SqlSession.P("@t" + i, it.TargetId <= 0 ? (object)DBNull.Value : it.TargetId));
                ps.Add(SqlSession.P("@r" + i, it.Result));
                ps.Add(SqlSession.P("@m" + i, Att.Cut(it.Message, 200)));
            }
            db.Exec(sb.ToString(), ps.ToArray());
        }

        /// <summary>按明细重算作业头：Done=已处理条数（成功+跳过+失败），Failed=失败条数；全部处理完后无失败=成功、有失败=部分失败；已取消保持 4。</summary>
        public static void RefreshCounts(SqlSession db, long jobId, string message = null)
        {
            db.Exec(@"
UPDATE j SET Total = t.total, Done = t.done, Failed = t.failed,
       Status = CASE WHEN j.Status = 4 THEN 4 WHEN t.pending > 0 THEN 1 WHEN t.failed > 0 THEN 3 ELSE 2 END,
       Finish_Time = CASE WHEN j.Status = 4 OR t.pending = 0 THEN ISNULL(j.Finish_Time, GETDATE()) ELSE NULL END,
       Message = COALESCE(@m, j.Message)
  FROM dbo.BS_KqBatchJob j
 CROSS JOIN (SELECT COUNT(1) AS total,
                    SUM(CASE WHEN Result <> 3 THEN 1 ELSE 0 END) AS done,
                    SUM(CASE WHEN Result = 2 THEN 1 ELSE 0 END) AS failed,
                    SUM(CASE WHEN Result = 3 THEN 1 ELSE 0 END) AS pending
               FROM dbo.BS_KqBatchJobItem WHERE Job_ID = @j) t
 WHERE j.Job_ID = @j", SqlSession.P("@j", jobId), SqlSession.P("@m", string.IsNullOrEmpty(message) ? null : Att.Cut(message, 400)));
        }

        private static Dictionary<string, object> LoadJob(SqlSession db, long jobId)
        {
            return db.QuerySingleRow("SELECT * FROM dbo.BS_KqBatchJob WHERE Job_ID=@j", SqlSession.P("@j", jobId));
        }

        public static AttResult GetJob(long jobId, string accountCode)
        {
            using (var db = SqlAccess.Open())
            {
                var job = LoadJob(db, jobId);
                if (job == null) return AttResult.Fail(404, "40401", "批量作业不存在");
                if (!string.Equals(Att.Str(job["Account_Code"]), accountCode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeAccountState, "该批量作业不属于当前账套，请切换账套后查看");
                return AttResult.Success(BuildJobDto(db, job));
            }
        }

        public static object BuildJobDto(SqlSession db, Dictionary<string, object> job)
        {
            var jobId = Convert.ToInt64(job["Job_ID"], CultureInfo.InvariantCulture);
            var counts = db.QuerySingleRow(@"SELECT COUNT(1) AS total, SUM(CASE WHEN Result=0 THEN 1 ELSE 0 END) AS success,
       SUM(CASE WHEN Result=1 THEN 1 ELSE 0 END) AS skipped, SUM(CASE WHEN Result=2 THEN 1 ELSE 0 END) AS failed, SUM(CASE WHEN Result=3 THEN 1 ELSE 0 END) AS pending
  FROM dbo.BS_KqBatchJobItem WHERE Job_ID=@j", SqlSession.P("@j", jobId));
            var total = counts == null ? 0 : Att.Int(counts["total"]);
            var success = counts == null || counts["success"] == null || counts["success"] == DBNull.Value ? 0 : Att.Int(counts["success"]);
            var skipped = counts == null || counts["skipped"] == null || counts["skipped"] == DBNull.Value ? 0 : Att.Int(counts["skipped"]);
            var failed = counts == null || counts["failed"] == null || counts["failed"] == DBNull.Value ? 0 : Att.Int(counts["failed"]);
            var pending = counts == null || counts["pending"] == null || counts["pending"] == DBNull.Value ? 0 : Att.Int(counts["pending"]);
            var done = total - pending;
            var rows = db.QueryRows(@"SELECT i.ID_KEY, i.Person_ID, i.WorkDate, i.Target_ID, i.Result, i.Message, sp.Person_No, sp.Person_Name
  FROM dbo.BS_KqBatchJobItem i LEFT JOIN dbo.ST_Person sp ON sp.Person_ID=i.Person_ID
 WHERE i.Job_ID=@j AND i.Result<>3 ORDER BY i.Result DESC, i.ID_KEY", SqlSession.P("@j", jobId));
            var items = rows.Take(500).Select(r => new
            {
                idKey = Convert.ToInt64(r["ID_KEY"], CultureInfo.InvariantCulture), personId = Att.Int(r["Person_ID"]),
                personNo = r["Person_No"] == null ? string.Empty : Att.Str(r["Person_No"]), personName = r["Person_Name"] == null ? string.Empty : Att.Str(r["Person_Name"]),
                workDate = r["WorkDate"] == null ? null : Att.Str(r["WorkDate"]), targetId = r["Target_ID"] == null ? (int?)null : Att.Int(r["Target_ID"]),
                result = Att.Int(r["Result"]), resultText = ItemResultText(Att.Int(r["Result"])), message = r["Message"] == null ? null : Att.Str(r["Message"]),
            }).ToList();
            var status = Att.Int(job["Status"]);
            return new
            {
                jobId, jobType = Att.Int(job["Job_Type"]), jobTypeText = JobTypeText(Att.Int(job["Job_Type"])),
                accountCode = Att.Str(job["Account_Code"]), startDate = job["Start_Date"] == null ? null : Att.Str(job["Start_Date"]),
                endDate = job["End_Date"] == null ? null : Att.Str(job["End_Date"]), classNo = job["Class_No"] == null ? null : Att.Str(job["Class_No"]),
                kindNo = job["Kind_No"] == null ? null : Att.Str(job["Kind_No"]), total, done, success, skipped, failed, pending,
                processed = done, progress = total <= 0 ? 100 : (int)Math.Min(100, Math.Round(100.0 * done / total)),
                status, statusText = JobStatusText(status), @operator = job["Operator"] == null ? string.Empty : Att.Str(job["Operator"]),
                createTime = Exc.ApiDateTime(job["Create_Time"]), finishTime = Exc.ApiDateTime(job["Finish_Time"]), message = job["Message"] == null ? string.Empty : Att.Str(job["Message"]),
                items, itemsTruncated = rows.Count > items.Count, failedItems = items.Where(x => x.result == 2).ToList(), skippedItems = items.Where(x => x.result == 1).ToList(),
            };
        }

        public static AttResult CancelJob(long jobId, string accountCode, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var job = LoadJob(db, jobId);
                if (job == null) return AttResult.Fail(404, "40401", "批量作业不存在");
                if (!string.Equals(Att.Str(job["Account_Code"]), accountCode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeAccountState, "该批量作业不属于当前账套");
                var status = Att.Int(job["Status"]);
                if (status != 0 && status != 1)
                    return AttResult.Fail(409, Exc.CodeBatchConflict, "仅排队中或运行中的作业可以取消（当前状态：" + JobStatusText(status) + "）");
                var msg = Att.Cut((job["Message"] == null ? string.Empty : Att.Str(job["Message"])) + "；已由 " + userNo + " 取消，已提交分片保留、未执行分片丢弃", 400);
                var affected = db.Exec("UPDATE dbo.BS_KqBatchJob SET Status=4, Finish_Time=ISNULL(Finish_Time, GETDATE()), Message=@m WHERE Job_ID=@j AND Status IN (0,1)",
                    SqlSession.P("@m", msg), SqlSession.P("@j", jobId));
                if (affected != 1) return AttResult.Fail(409, Exc.CodeBatchConflict, "作业状态已变化，请刷新后重试");
                Att.Audit(db, userNo, "exception", "cancel-job", "BS_KqBatchJob", jobId.ToString(CultureInfo.InvariantCulture),
                    status + " done=" + Att.Int(job["Done"]), "4 cancelled", "取消批量登记作业");
                return AttResult.Success(BuildJobDto(db, LoadJob(db, jobId)));
            }
        }

        /// <summary>后台轮询：每次处理一个作业的一个分片（默认 50 条明细），单片内逐条处理，取消后立即停止后续条目。</summary>
        public static bool ProcessPendingJobs()
        {
            using (var db = SqlAccess.Open())
            {
                if (!Att.TryAppLock(db, LockWorker, 0)) return false;
                try
                {
                    var job = db.QuerySingleRow("SELECT TOP 1 * FROM dbo.BS_KqBatchJob WHERE Status IN (0,1) ORDER BY Job_ID");
                    if (job == null) return false;
                    var jobId = Convert.ToInt64(job["Job_ID"], CultureInfo.InvariantCulture);
                    var acct = Att.Str(job["Account_Code"]);
                    var flag = db.Scalar("SELECT Account_Flag FROM dbo.KQ_Account WHERE Account_Code=@c", SqlSession.P("@c", acct));
                    if (flag == null || Att.Int(flag) != 0)
                    {
                        db.Exec("UPDATE dbo.BS_KqBatchJob SET Status=4, Finish_Time=ISNULL(Finish_Time, GETDATE()), Message=@m WHERE Job_ID=@j AND Status IN (0,1)",
                            SqlSession.P("@m", "账套已结转或不存在，作业终止"), SqlSession.P("@j", jobId));
                        return true;
                    }
                    db.Exec("UPDATE dbo.BS_KqBatchJob SET Status=1, Message=CASE WHEN ISNULL(Message,'') IN ('','排队中') THEN '后台处理中' ELSE Message END WHERE Job_ID=@j AND Status=0",
                        SqlSession.P("@j", jobId));
                    var pageSize = Math.Max(1, Math.Min(200, Att.ConfigInt(db, "Kq.Exception.BatchPageSize", 50)));
                    var items = db.QueryRows("SELECT TOP " + pageSize.ToString(CultureInfo.InvariantCulture) + " * FROM dbo.BS_KqBatchJobItem WHERE Job_ID=@j AND Result=3 ORDER BY ID_KEY", SqlSession.P("@j", jobId));
                    if (items.Count == 0)
                    {
                        RefreshCounts(db, jobId);
                        return true;
                    }
                    var param = Exc.UnpackParams(Att.Str(job["Param_Desc"]));
                    var jobType = Att.Int(job["Job_Type"]);
                    foreach (var item in items)
                    {
                        var current = db.Scalar("SELECT Status FROM dbo.BS_KqBatchJob WHERE Job_ID=@j", SqlSession.P("@j", jobId));
                        if (current == null || Att.Int(current) == 4) break;
                        var itemId = Convert.ToInt64(item["ID_KEY"], CultureInfo.InvariantCulture);
                        var personId = Att.Int(item["Person_ID"]);
                        var workDate = item["WorkDate"] == null ? string.Empty : Att.Str(item["WorkDate"]);
                        var payload = item["Message"] == null ? string.Empty : Att.Str(item["Message"]);
                        int result; string message;
                        try
                        {
                            db.Begin();
                            try
                            {
                                ExecuteItem(db, job, param, jobType, personId, workDate, payload, out result, out message);
                                db.Exec("UPDATE dbo.BS_KqBatchJobItem SET Result=@r, Message=@m WHERE ID_KEY=@id AND Result=3",
                                    SqlSession.P("@r", result), SqlSession.P("@m", Att.Cut(message, 200)), SqlSession.P("@id", itemId));
                                db.Commit();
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
                                db.Exec("UPDATE dbo.BS_KqBatchJobItem SET Result=2, Message=@m WHERE ID_KEY=@id AND Result=3",
                                    SqlSession.P("@m", Att.Cut("处理失败：" + ex.Message, 200)), SqlSession.P("@id", itemId));
                            }
                            catch { /* 下轮继续 */ }
                        }
                    }
                    RefreshCounts(db, jobId);
                    return true;
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockWorker);
                }
            }
        }

        private static void ExecuteItem(SqlSession db, Dictionary<string, object> job, Dictionary<string, string> param, int jobType,
            int personId, string workDate, string payload, out int result, out string message)
        {
            var operatorNo = job["Operator"] == null ? string.Empty : Att.Str(job["Operator"]);
            var jobId = Convert.ToInt64(job["Job_ID"], CultureInfo.InvariantCulture);
            if (jobType == 1) AttendanceExceptionLeaves.ExecuteJobItem(db, param, jobId, personId, workDate, operatorNo, out result, out message);
            else if (jobType == 2) AttendanceExceptionClassAdjust.ExecuteJobItem(db, param, jobId, personId, workDate, payload, operatorNo, out result, out message);
            else if (jobType == 3) AttendanceExceptionRest.ExecuteJobItem(db, param, jobId, personId, workDate, operatorNo, out result, out message);
            else if (jobType >= 4 && jobType <= 6) AttendanceExceptionBatchExtra.ExecuteJobItem(db, param, jobType, jobId, personId, workDate, operatorNo, out result, out message);
            else { result = 2; message = "未知作业类型"; }
        }
    }
}

using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Data.SqlClient;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 加班登记 / 增补刷卡 / 补出勤补加班的批量登记共享实现。
    /// 口径对齐 CS：uOvertimeBatch / uSupplyTimeBatch / uFillAttendBatch + uBatchBase，
    /// 即「选定人员 × 起止日期逐日 INSERT ... WHERE NOT EXISTS 去重」，并在 BS 侧补预演、审核锁、日志与后台作业。
    /// </summary>
    public static class AttendanceExceptionBatchExtra
    {
        public const int JobOvertime = 4;
        public const int JobSupply = 5;
        public const int JobFill = 6;

        private class BatchCtx
        {
            public string Kind;
            public string Table;
            public int JobType;
            public string Label;
            public DateTime Bgn;
            public DateTime End;
            public int Days;
            public List<int> PersonIds = new List<int>();
            public List<Exc.PersonCtx> Valid = new List<Exc.PersonCtx>();
            public List<int> Invalid = new List<int>();
            public int TotalSlots;
            public string RequestHash;
            public string ParamDesc;
            public List<string> Warnings = new List<string>();
            public double Hour;
            public int FillClass;
            public int SupplyClass;
            public string SupplyTime;
            public string SupplyReason = string.Empty;
            public string Remark = string.Empty;
        }

        private class SlotInfo
        {
            public int PersonId;
            public string Date;
            public string Action;
            public string Message;
            public int ExistingId;
            public bool Audited;
        }

        private static bool NormalizeTime(string raw, out string normalized)
        {
            normalized = null;
            var s = (raw ?? string.Empty).Trim();
            if (s.Length == 0) return false;
            var m = Regex.Match(s, @"^([01]?\d|2[0-3]):([0-5]\d)$");
            if (!m.Success) return false;
            normalized = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture)
                + ":" + m.Groups[2].Value;
            return true;
        }

        private static int TimeMinutes(string hhmm)
        {
            if (string.IsNullOrEmpty(hhmm) || hhmm.Length != 5 || hhmm[2] != ':') return -1;
            int h, m;
            if (!int.TryParse(hhmm.Substring(0, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out h)) return -1;
            if (!int.TryParse(hhmm.Substring(3, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return -1;
            return h * 60 + m;
        }

        private static string Hash(string raw)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(raw))).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static AttResult BuildBatch(SqlSession db, string kind, AttExtraBatchRequest req, AttAccountCtx ctx, string userNo, out BatchCtx bctx)
        {
            bctx = new BatchCtx();
            bctx.Kind = kind;
            if (kind == "overtime") { bctx.Table = Exc.TableOvertime; bctx.JobType = JobOvertime; bctx.Label = "批量加班登记"; }
            else if (kind == "supply") { bctx.Table = Exc.TableSupply; bctx.JobType = JobSupply; bctx.Label = "批量增补刷卡"; }
            else { bctx.Kind = "fill"; bctx.Table = Exc.TableFill; bctx.JobType = JobFill; bctx.Label = "批量补出勤补加班"; }
            if (req == null) return AttResult.Fail(400, Exc.CodeParam, "请求内容不能为空");
            DateTime bgn, end;
            if (!Att.IsDate((req.DateBgn ?? string.Empty).Trim(), out bgn) || !Att.IsDate((req.DateEnd ?? string.Empty).Trim(), out end))
                return AttResult.Fail(400, Exc.CodeBatchParam, bctx.Label + "的起止日期格式应为 yyyy-MM-dd");
            if (end < bgn) return AttResult.Fail(400, Exc.CodeBatchParam, "结束日期不能早于开始日期");
            var supplyRule = kind == "supply";
            if ((supplyRule ? !Exc.InAccountForSupply(ctx, bgn) : !Exc.InAccount(ctx, bgn)) ||
                (supplyRule ? !Exc.InAccountForSupply(ctx, end) : !Exc.InAccount(ctx, end)))
                return AttResult.Fail(409, Exc.CodeDate, bctx.Label + "起止日期必须落在当前账套可登记区间内" + (supplyRule ? "（补卡最多可提前至账套起始日前 1 天）" : string.Empty));
            bctx.Bgn = bgn; bctx.End = end; bctx.Days = (end - bgn).Days + 1;
            if (bctx.Days > 366) return AttResult.Fail(400, Exc.CodeBatchParam, "单次日期跨度不能超过 366 天");
            var ids = (req.PersonIds ?? new List<int>()).Where(i => i > 0).Distinct().OrderBy(i => i).ToList();
            if (ids.Count == 0) return AttResult.Fail(400, Exc.CodeBatchParam, "请至少选择一名人员");
            if (ids.Count > 5000) return AttResult.Fail(400, Exc.CodeBatchParam, "单次批量登记人员不能超过 5000 人");
            bctx.PersonIds = ids;
            bctx.Remark = (req.Remark ?? string.Empty).Trim();
            if (Att.DbLen(bctx.Remark) > 100) return AttResult.Fail(400, Exc.CodeParam, "备注长度不能超过 100 字节");

            if (kind == "overtime")
            {
                var hour = req.OverHour ?? 0;
                if (double.IsNaN(hour) || double.IsInfinity(hour) || hour <= 0 || hour > 24)
                    return AttResult.Fail(400, Exc.CodeParam, "加班工时必填，且必须大于 0 小时、不超过 24 小时");
                bctx.Hour = Math.Round(hour, 2);
                bctx.ParamDesc = Exc.PackParams("h", Exc.Round2(bctx.Hour), "r", Att.Cut(bctx.Remark, 60));
            }
            else if (kind == "fill")
            {
                if (!req.FillClass.HasValue || (req.FillClass.Value != 0 && req.FillClass.Value != 1))
                    return AttResult.Fail(400, Exc.CodeParam, "类别只能为 0（补出勤）或 1（补加班）");
                bctx.FillClass = req.FillClass.Value;
                var hour = req.FillHour ?? 0;
                if (double.IsNaN(hour) || double.IsInfinity(hour) || hour <= 0 || hour > 24)
                    return AttResult.Fail(400, Exc.CodeParam, "补计工时必填，且必须大于 0 小时、不超过 24 小时");
                bctx.Hour = Math.Round(hour, 2);
                bctx.ParamDesc = Exc.PackParams("c", bctx.FillClass.ToString(CultureInfo.InvariantCulture), "h", Exc.Round2(bctx.Hour), "r", Att.Cut(bctx.Remark, 60));
            }
            else
            {
                string time;
                if (!NormalizeTime(req.SupplyTime, out time))
                    return AttResult.Fail(400, Exc.CodeParam, "补卡时刻必填，格式应为 HH:mm（00:00–23:59，不含秒）");
                bctx.SupplyTime = time;
                if (!req.SupplyClass.HasValue || req.SupplyClass.Value < 0 || req.SupplyClass.Value > 2)
                    return AttResult.Fail(400, Exc.CodeParam, "补卡类别只能为 0（进/出）、1（只用进）或 2（只用出）");
                bctx.SupplyClass = req.SupplyClass.Value;
                bctx.SupplyReason = (req.SupplyReason ?? string.Empty).Trim();
                if (Att.DbLen(bctx.SupplyReason) > 40) return AttResult.Fail(400, Exc.CodeParam, "补卡原因长度不能超过 40 字节");
                bctx.ParamDesc = Exc.PackParams("t", bctx.SupplyTime, "c", bctx.SupplyClass.ToString(CultureInfo.InvariantCulture),
                    "sr", Att.Cut(bctx.SupplyReason, 40), "r", Att.Cut(bctx.Remark, 60));
                bctx.Warnings.Add("按 CS 批量口径仅校验同人同日同时刻去重；真实刷卡与微信申请冲突在预演中提示，不自动阻断");
            }

            bool unrestricted;
            var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            bctx.Valid = new List<Exc.PersonCtx>(); bctx.Invalid = new List<int>();
            foreach (var pid in ids)
            {
                var p = Exc.LoadPerson(db, pid);
                if (p == null || !p.Active) { bctx.Invalid.Add(pid); continue; }
                if (!unrestricted && !allowed.Contains(p.DeptId))
                    return AttResult.Fail(403, Att.CodeOutOfScope, "人员[" + p.PersonName + "]不在您的部门数据范围内，不能批量登记");
                bctx.Valid.Add(p);
            }
            if (bctx.Valid.Count == 0) return AttResult.Fail(409, Att.CodePerson, "所选人员均已停用或不存在，无法批量登记");
            bctx.TotalSlots = bctx.Valid.Count * bctx.Days;
            var rawParts = new List<string>
            {
                kind, Att.DateText(bgn), Att.DateText(end), string.Join(",", ids.Select(x => x.ToString(CultureInfo.InvariantCulture))),
                Exc.Round2(bctx.Hour), bctx.FillClass.ToString(CultureInfo.InvariantCulture), bctx.SupplyTime,
                bctx.SupplyClass.ToString(CultureInfo.InvariantCulture), bctx.SupplyReason, bctx.Remark,
            };
            bctx.RequestHash = Hash(string.Join("|", rawParts));
            return null;
        }

        private static string SlotKey(BatchCtx bctx, int personId, string date)
        {
            if (bctx.Kind == "fill") return personId + "|" + date + "|" + bctx.FillClass.ToString(CultureInfo.InvariantCulture);
            if (bctx.Kind == "supply") return personId + "|" + date + "|" + bctx.SupplyTime;
            return personId + "|" + date;
        }

        private static string DateColumn(BatchCtx bctx)
        {
            if (bctx.Kind == "fill") return "Fill_Date";
            if (bctx.Kind == "supply") return "Supply_Date";
            return "Over_Date";
        }

        private static string ExistingMessage(BatchCtx bctx)
        {
            if (bctx.Kind == "fill") return "已存在" + AttendanceExceptionFill.ClassText(bctx.FillClass) + "记录，跳过";
            if (bctx.Kind == "supply") return "已存在同人同日同时刻补卡记录，跳过";
            return "已存在加班记录，跳过";
        }

        private static List<SlotInfo> ComputeSlots(SqlSession db, BatchCtx bctx, Exc.AuditEnv env, bool lockRows)
        {
            var col = DateColumn(bctx);
            var extra = bctx.Kind == "supply" ? ", Supply_Time" : bctx.Kind == "fill" ? ", Fill_Class" : string.Empty;
            var hint = lockRows ? " WITH (UPDLOCK, HOLDLOCK)" : string.Empty;
            var rows = db.QueryRows("SELECT ID_KEY, Person_ID, " + col + extra + " FROM dbo." + bctx.Table + hint
                + " WHERE " + col + ">=@b AND " + col + "<=@e",
                SqlSession.P("@b", Att.DateText(bctx.Bgn)), SqlSession.P("@e", Att.DateText(bctx.End)));
            var audited = env.Enabled ? Exc.LoadAuditedIds(db, bctx.Table, rows.Select(r => Att.Int(r["ID_KEY"]))) : new HashSet<int>();
            var existing = new Dictionary<string, KeyValuePair<int, bool>>(StringComparer.OrdinalIgnoreCase);
            if (bctx.Kind == "fill")
            {
                foreach (var r in rows)
                    existing[Att.Int(r["Person_ID"]) + "|" + Att.Str(r[col]) + "|" + Att.Int(r["Fill_Class"]).ToString(CultureInfo.InvariantCulture)]
                        = new KeyValuePair<int, bool>(Att.Int(r["ID_KEY"]), env.Enabled && audited.Contains(Att.Int(r["ID_KEY"])));
            }
            else if (bctx.Kind == "supply")
            {
                foreach (var r in rows)
                    existing[Att.Int(r["Person_ID"]) + "|" + Att.Str(r[col]) + "|" + Att.Str(r["Supply_Time"])]
                        = new KeyValuePair<int, bool>(Att.Int(r["ID_KEY"]), env.Enabled && audited.Contains(Att.Int(r["ID_KEY"])));
            }
            else
            {
                foreach (var r in rows)
                    existing[Att.Int(r["Person_ID"]) + "|" + Att.Str(r[col])]
                        = new KeyValuePair<int, bool>(Att.Int(r["ID_KEY"]), env.Enabled && audited.Contains(Att.Int(r["ID_KEY"])));
            }
            var list = new List<SlotInfo>(bctx.TotalSlots);
            foreach (var p in bctx.Valid)
                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                {
                    var ds = Att.DateText(d);
                    var key = SlotKey(bctx, p.PersonId, ds);
                    if (existing.ContainsKey(key))
                    {
                        var ex = existing[key];
                        list.Add(new SlotInfo
                        {
                            PersonId = p.PersonId, Date = ds,
                            Action = ex.Value ? "skipAudited" : "skipExisting",
                            Message = ex.Value ? "已审核记录，跳过" : ExistingMessage(bctx),
                            ExistingId = ex.Key, Audited = ex.Value,
                        });
                    }
                    else list.Add(new SlotInfo { PersonId = p.PersonId, Date = ds, Action = "insert", Message = "将写入" });
                }
            return list;
        }

        /// <summary>增补刷卡预演潜在冲突估算（真实刷卡容差 / 微信待审批申请），仅抽查前 500 条待写入槽位。</summary>
        private static int SupplyPotentialConflicts(SqlSession db, BatchCtx bctx, List<SlotInfo> slots)
        {
            var inserts = slots.Where(s => s.Action == "insert").Take(500).ToList();
            if (inserts.Count == 0) return 0;
            var brushMinutes = 0;
            try { brushMinutes = Att.Int(db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code='Brush_Time' ORDER BY Param_ID DESC"), 0); } catch { brushMinutes = 0; }
            var brush = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var rows = db.QueryRows("SELECT Person_ID, Brush_Date, Brush_Data FROM dbo.KQ_BrushCard WHERE Brush_Date>=@b AND Brush_Date<=@e",
                    SqlSession.P("@b", Att.DateText(bctx.Bgn)), SqlSession.P("@e", Att.DateText(bctx.End)));
                foreach (var r in rows)
                {
                    var key = Att.Int(r["Person_ID"]) + "|" + Att.Str(r["Brush_Date"]);
                    List<int> mins;
                    if (!brush.TryGetValue(key, out mins)) { mins = new List<int>(); brush[key] = mins; }
                    foreach (Match m in Regex.Matches(Att.Str(r["Brush_Data"]), @"\b([01]?\d|2[0-3]):[0-5]\d\b"))
                    {
                        var mm = TimeMinutes(m.Value.Length == 4 ? "0" + m.Value : m.Value);
                        if (mm >= 0) mins.Add(mm);
                    }
                }
            }
            catch { /* 刷卡表缺失时忽略 */ }
            var applyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var rows = db.QueryRows("SELECT Person_ID, Supply_Date, Appeal_Date FROM dbo.WX_KQ_Apply WHERE Status IN (0,1) AND Apply_Type IN ('resign','appeal')");
                foreach (var r in rows)
                {
                    var d = Att.Str(r["Supply_Date"]); if (string.IsNullOrEmpty(d)) d = Att.Str(r["Appeal_Date"]);
                    if (!string.IsNullOrEmpty(d)) applyKeys.Add(Att.Int(r["Person_ID"]) + "|" + d);
                }
            }
            catch { /* 微信申请表缺失时忽略 */ }
            var target = TimeMinutes(bctx.SupplyTime);
            var count = 0;
            foreach (var s in inserts)
            {
                var key = s.PersonId + "|" + s.Date;
                List<int> mins;
                if (brush.TryGetValue(key, out mins) && mins.Any(m => Math.Abs(m - target) <= brushMinutes)) { count++; continue; }
                if (applyKeys.Contains(key)) count++;
            }
            return count;
        }

        public static AttResult BatchPreview(string kind, AttExtraBatchRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Att.RequireAccount(db, kqAccount, false, out ctx);
                if (fail != null) return fail;
                BatchCtx bctx;
                fail = BuildBatch(db, kind, req, ctx, userNo, out bctx);
                if (fail != null) return fail;
                var env = Exc.LoadAuditEnv(db);
                var slots = ComputeSlots(db, bctx, env, false);
                var writeFail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                var potential = bctx.Kind == "supply" ? SupplyPotentialConflicts(db, bctx, slots) : 0;
                var warns = new List<string>(bctx.Warnings);
                if (bctx.Invalid.Count > 0) warns.Add("有 " + bctx.Invalid.Count + " 名人员已停用或不存在，执行时将跳过");
                if (potential > 0) warns.Add("预演抽查发现 " + potential + " 条潜在真实刷卡或微信申请冲突（按 CS 口径仅提示、不阻断，请核对作业明细）");
                return AttResult.Success(new
                {
                    dateBgn = Att.DateText(bctx.Bgn), dateEnd = Att.DateText(bctx.End), days = bctx.Days,
                    validPersons = bctx.Valid.Count, invalidPersons = bctx.Invalid.Count, invalidPersonIds = bctx.Invalid,
                    totalSlots = bctx.TotalSlots, willInsert = slots.Count(s => s.Action == "insert"),
                    skipExisting = slots.Count(s => s.Action == "skipExisting"), skipAudited = slots.Count(s => s.Action == "skipAudited"),
                    potentialConflicts = potential,
                    requestHash = bctx.RequestHash, writable = writeFail == null, noWriteReason = writeFail == null ? null : writeFail.Message,
                    estimatedAsync = slots.Count(s => s.Action == "insert") > Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100)),
                    samples = slots.Take(100).Select(s => new { s.PersonId, s.Date, s.Action, s.Message }).ToList(),
                    warning = Exc.MergeWarnings(warns.ToArray()),
                });
            }
        }

        private static int InsertRow(SqlSession db, BatchCtx bctx, SlotInfo s, string userNo)
        {
            if (bctx.Kind == "overtime")
            {
                return Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_Overtime(Person_ID, Over_Date, Over_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", s.PersonId), SqlSession.P("@d", s.Date), SqlSession.P("@h", bctx.Hour),
                    SqlSession.P("@r", bctx.Remark.Length == 0 ? null : bctx.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
            }
            if (bctx.Kind == "fill")
            {
                return Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_FillAttend(Person_ID, Fill_Date, Fill_Class, Fill_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", s.PersonId), SqlSession.P("@d", s.Date), SqlSession.P("@c", bctx.FillClass), SqlSession.P("@h", bctx.Hour),
                    SqlSession.P("@r", bctx.Remark.Length == 0 ? null : bctx.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
            }
            return Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_SupplyTime(Person_ID, Supply_Date, Supply_Time, Supply_Class, Supply_Reason, Remark, User_No, Update_Date)
VALUES (@p, @d, @t, @c, @sr, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                SqlSession.P("@p", s.PersonId), SqlSession.P("@d", s.Date), SqlSession.P("@t", bctx.SupplyTime), SqlSession.P("@c", bctx.SupplyClass),
                SqlSession.P("@sr", bctx.SupplyReason.Length == 0 ? null : bctx.SupplyReason),
                SqlSession.P("@r", bctx.Remark.Length == 0 ? null : bctx.Remark), SqlSession.P("@u", Att.Cut(userNo, 20))), CultureInfo.InvariantCulture);
        }

        private static string Snapshot(BatchCtx bctx, SlotInfo s)
        {
            if (bctx.Kind == "overtime")
                return Exc.Snap("Person_ID", s.PersonId, "Over_Date", s.Date, "Over_Hour", Exc.Round2(bctx.Hour), "Remark", bctx.Remark);
            if (bctx.Kind == "fill")
                return Exc.Snap("Person_ID", s.PersonId, "Fill_Date", s.Date, "Fill_Class", bctx.FillClass, "Fill_Hour", Exc.Round2(bctx.Hour), "Remark", bctx.Remark);
            return Exc.Snap("Person_ID", s.PersonId, "Supply_Date", s.Date, "Supply_Time", bctx.SupplyTime, "Supply_Class", bctx.SupplyClass,
                "Supply_Reason", bctx.SupplyReason, "Remark", bctx.Remark);
        }

        public static AttResult Batch(string kind, AttExtraBatchRequest req, string kqAccount, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                AttAccountCtx ctx;
                var fail = Exc.RequireWriteAccount(db, kqAccount, out ctx);
                if (fail != null) return fail;
                BatchCtx bctx;
                fail = BuildBatch(db, kind, req, ctx, userNo, out bctx);
                if (fail != null) return fail;
                if (!string.IsNullOrWhiteSpace(req.RequestHash) && !string.Equals(req.RequestHash.Trim(), bctx.RequestHash, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Exc.CodeBatchParam, "执行参数与预演不一致，请重新预演后再执行");
                var env = Exc.LoadAuditEnv(db);
                var preSlots = ComputeSlots(db, bctx, env, false);
                var limit = Math.Max(1, Att.ConfigInt(db, "Kq.Exception.BatchSyncLimit", 100));
                var async = preSlots.Count(s => s.Action == "insert") > limit;
                var lockRes = "KQ.Exception.Batch." + ctx.AccountCode;
                if (!Att.TryAppLock(db, lockRes, 3000))
                    return AttResult.Fail(409, Exc.CodeBatchConflict, "当前账套有其他批量登记作业正在保存，请稍后重试");
                try
                {
                    if (async)
                    {
                        db.Begin();
                        try
                        {
                            var jobId = AttendanceExceptionJobs.CreateJob(db, bctx.JobType, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End),
                                null, null, bctx.ParamDesc, bctx.TotalSlots, userNo, "排队中", 0);
                            var pending = new List<AttendanceExceptionJobs.JobItem>(bctx.TotalSlots);
                            foreach (var p in bctx.Valid)
                                for (var d = bctx.Bgn; d <= bctx.End; d = d.AddDays(1))
                                    pending.Add(new AttendanceExceptionJobs.JobItem { PersonId = p.PersonId, Date = Att.DateText(d), Message = "PENDING", Result = 3 });
                            AttendanceExceptionJobs.AddItems(db, jobId, pending);
                            Att.Audit(db, userNo, "exception", "batch-extra", "BS_KqBatchJob", jobId.ToString(CultureInfo.InvariantCulture),
                                null, "slots=" + bctx.TotalSlots, bctx.Label + "转异步作业");
                            db.Commit();
                            var warns = bctx.Warnings.Concat(new[] { "预计新增 " + preSlots.Count(s => s.Action == "insert") + " 条，已转后台作业分片执行，请在作业进度中查看结果" }).ToArray();
                            return AttResult.Success(new
                            {
                                jobId, async = true, status = 0, statusText = AttendanceExceptionJobs.JobStatusText(0), total = bctx.TotalSlots,
                                inserted = 0, skipped = 0, failed = 0, requestHash = bctx.RequestHash, needRecalc = false,
                                warning = Exc.MergeWarnings(warns), message = bctx.Label + "已提交后台作业",
                            });
                        }
                        catch { db.Rollback(); throw; }
                    }

                    db.Begin();
                    try
                    {
                        var slots = ComputeSlots(db, bctx, env, true);
                        var plus = slots.Where(s => s.Action == "insert").ToList();
                        var jobId = AttendanceExceptionJobs.CreateJob(db, bctx.JobType, ctx.AccountCode, Att.DateText(bctx.Bgn), Att.DateText(bctx.End),
                            null, null, bctx.ParamDesc, slots.Count, userNo, bctx.Label + "同步执行", 1);
                        var items = new List<AttendanceExceptionJobs.JobItem>(slots.Count);
                        foreach (var s in slots)
                        {
                            if (s.Action == "insert")
                            {
                                var id = InsertRow(db, bctx, s, userNo);
                                Exc.WriteLog(db, bctx.Table, id, 1, "*", null, Snapshot(bctx, s), 2, userNo, "BS " + bctx.Label);
                                items.Add(new AttendanceExceptionJobs.JobItem { PersonId = s.PersonId, Date = s.Date, Message = "已写入", Result = 0, TargetId = id });
                            }
                            else items.Add(new AttendanceExceptionJobs.JobItem { PersonId = s.PersonId, Date = s.Date, Message = s.Message, Result = 1, TargetId = s.ExistingId });
                        }
                        AttendanceExceptionJobs.AddItems(db, jobId, items);
                        var skipExisting = slots.Count(s => s.Action == "skipExisting");
                        var skipAudited = slots.Count(s => s.Action == "skipAudited");
                        var msg = bctx.Label + "完成：写入 " + plus.Count + " 条，跳过已存在 " + skipExisting + " 条、已审核 " + skipAudited + " 条";
                        AttendanceExceptionJobs.RefreshCounts(db, jobId, msg);
                        var needRecalc = plus.Count > 0 && Exc.NeedRecalc(db, bctx.Valid[0].PersonId, bctx.Bgn);
                        Att.Audit(db, userNo, "exception", "batch-extra", bctx.Table, jobId.ToString(CultureInfo.InvariantCulture),
                            null, "inserted=" + plus.Count + " skipped=" + (slots.Count - plus.Count), msg);
                        db.Commit();
                        var recalc = Exc.RecalcText(needRecalc);
                        var warns = bctx.Warnings.Concat(bctx.Invalid.Count > 0 ? new[] { "有 " + bctx.Invalid.Count + " 名人员已停用或不存在，已跳过" } : new string[0])
                            .Concat(new[] { recalc }).ToArray();
                        return AttResult.Success(new
                        {
                            jobId, async = false, status = 2, statusText = AttendanceExceptionJobs.JobStatusText(2), total = slots.Count,
                            inserted = plus.Count, skipped = skipExisting + skipAudited, skipExisting, skipAudited, failed = 0,
                            invalidPersons = bctx.Invalid.Count, requestHash = bctx.RequestHash, needRecalc,
                            warning = Exc.MergeWarnings(warns), message = msg,
                        }, recalc, msg);
                    }
                    catch { db.Rollback(); throw; }
                }
                finally { Att.ReleaseAppLock(db, lockRes); }
            }
        }

        /// <summary>后台作业分片执行单条明细（按同人同日/同类别/同补卡时刻去重）。</summary>
        public static void ExecuteJobItem(SqlSession db, Dictionary<string, string> param, int jobType,
            long jobId, int personId, string workDate, string operatorNo, out int result, out string message)
        {
            DateTime d;
            if (!Att.IsDate(workDate, out d)) { result = 2; message = "作业明细日期无效"; return; }
            string hText, cText, tText, srText, rText;
            param.TryGetValue("h", out hText); param.TryGetValue("c", out cText); param.TryGetValue("t", out tText);
            param.TryGetValue("sr", out srText); param.TryGetValue("r", out rText);
            var hour = 0.0; double.TryParse(hText ?? "0", NumberStyles.Any, CultureInfo.InvariantCulture, out hour);
            var cls = 0; int.TryParse(cText ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out cls);
            var remark = rText ?? string.Empty;
            var table = jobType == JobOvertime ? Exc.TableOvertime : jobType == JobSupply ? Exc.TableSupply : Exc.TableFill;

            string where, col;
            if (jobType == JobOvertime) { col = "Over_Date"; where = "Person_ID=@p AND Over_Date=@d"; }
            else if (jobType == JobSupply) { col = "Supply_Date"; where = "Person_ID=@p AND Supply_Date=@d AND Supply_Time=@t"; }
            else { col = "Fill_Date"; where = "Person_ID=@p AND Fill_Date=@d AND Fill_Class=@c"; }

            var sqlParams = new List<SqlParameter> { SqlSession.P("@p", personId), SqlSession.P("@d", workDate) };
            if (jobType == JobSupply) sqlParams.Add(SqlSession.P("@t", tText ?? string.Empty));
            if (jobType == JobFill) sqlParams.Add(SqlSession.P("@c", cls));
            var existing = db.QuerySingleRow("SELECT ID_KEY FROM dbo." + table + " WITH (UPDLOCK, ROWLOCK) WHERE " + where, sqlParams.ToArray());
            if (existing != null)
            {
                var exId = Att.Int(existing["ID_KEY"]);
                var env = Exc.LoadAuditEnv(db);
                result = 1;
                message = env.Enabled && Exc.IsAudited(db, table, exId) ? "已审核记录，跳过"
                    : jobType == JobSupply ? "已存在同人同日同时刻补卡记录，跳过"
                    : jobType == JobFill ? "已存在" + AttendanceExceptionFill.ClassText(cls) + "记录，跳过"
                    : "已存在加班记录，跳过";
                return;
            }

            int id; string snap; string label;
            if (jobType == JobOvertime)
            {
                id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_Overtime(Person_ID, Over_Date, Over_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@h", hour),
                    SqlSession.P("@r", remark.Length == 0 ? null : remark), SqlSession.P("@u", Att.Cut(operatorNo, 20))), CultureInfo.InvariantCulture);
                snap = Exc.Snap("Person_ID", personId, "Over_Date", workDate, "Over_Hour", Exc.Round2(hour), "Remark", remark);
                label = "批量加班登记";
            }
            else if (jobType == JobSupply)
            {
                var reason = srText ?? string.Empty;
                id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_SupplyTime(Person_ID, Supply_Date, Supply_Time, Supply_Class, Supply_Reason, Remark, User_No, Update_Date)
VALUES (@p, @d, @t, @c, @sr, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@t", tText ?? string.Empty), SqlSession.P("@c", cls),
                    SqlSession.P("@sr", reason.Length == 0 ? null : reason), SqlSession.P("@r", remark.Length == 0 ? null : remark),
                    SqlSession.P("@u", Att.Cut(operatorNo, 20))), CultureInfo.InvariantCulture);
                snap = Exc.Snap("Person_ID", personId, "Supply_Date", workDate, "Supply_Time", tText ?? string.Empty, "Supply_Class", cls,
                    "Supply_Reason", reason, "Remark", remark);
                label = "批量增补刷卡";
            }
            else
            {
                id = Convert.ToInt32(db.Scalar(@"INSERT INTO dbo.KQ_FillAttend(Person_ID, Fill_Date, Fill_Class, Fill_Hour, Remark, User_No, Update_Date)
VALUES (@p, @d, @c, @h, @r, @u, GETDATE()); SELECT CAST(SCOPE_IDENTITY() AS int);",
                    SqlSession.P("@p", personId), SqlSession.P("@d", workDate), SqlSession.P("@c", cls), SqlSession.P("@h", hour),
                    SqlSession.P("@r", remark.Length == 0 ? null : remark), SqlSession.P("@u", Att.Cut(operatorNo, 20))), CultureInfo.InvariantCulture);
                snap = Exc.Snap("Person_ID", personId, "Fill_Date", workDate, "Fill_Class", cls, "Fill_Hour", Exc.Round2(hour), "Remark", remark);
                label = "批量补出勤补加班";
            }
            Exc.WriteLog(db, table, id, 1, "*", null, snap, 2, operatorNo, "BS " + label + "后台作业#" + jobId.ToString(CultureInfo.InvariantCulture));
            result = 0; message = "已写入";
        }
    }
}

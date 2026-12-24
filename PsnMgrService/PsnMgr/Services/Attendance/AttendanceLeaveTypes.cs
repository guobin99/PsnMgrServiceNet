using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>假种定义：KQ_LeaveKind + BS 三列（启用/排序/备注），引用保护基于 KQ_Leave 与 KQ_LeaveHistory。</summary>
    public static class AttendanceLeaveTypes
    {
        private class LeaveRow
        {
            public string KindNo { get; set; }
            public string KindName { get; set; }
            public string KindCode { get; set; }
            public bool IsDeduct { get; set; }
            public bool Enabled { get; set; }
            public int SortNo { get; set; }
            public string Remark { get; set; }
            public int CurrentUsage { get; set; }
            public int HistoryUsage { get; set; }
        }

        private static bool InMonthlyRange(string kindNo)
        {
            if (string.IsNullOrEmpty(kindNo) || kindNo.Length != 4 || kindNo[0] != 'J') return false;
            int n;
            if (!int.TryParse(kindNo.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return false;
            return n >= 101 && n <= 118;
        }

        private static LeaveRow LoadOne(SqlSession db, string kindNo)
        {
            var r = db.QuerySingleRow(@"
SELECT k.Kind_No, k.Kind_Name, k.Kind_Code, k.Is_Deduct, ISNULL(k.BS_Is_Enable,1) AS BS_Is_Enable, ISNULL(k.BS_Sort_No,0) AS BS_Sort_No, k.BS_Remark,
       (SELECT COUNT(1) FROM dbo.KQ_Leave l WHERE l.Kind_No=k.Kind_No) AS CurrentUsage,
       (SELECT COUNT(1) FROM dbo.KQ_LeaveHistory h WHERE h.Kind_No=k.Kind_No) AS HistoryUsage
  FROM dbo.KQ_LeaveKind k WHERE k.Kind_No=@no", SqlSession.P("@no", kindNo));
            return r == null ? null : Map(r);
        }

        private static LeaveRow Map(Dictionary<string, object> r)
        {
            return new LeaveRow
            {
                KindNo = Att.Str(r["Kind_No"]),
                KindName = Att.Str(r["Kind_Name"]),
                KindCode = r["Kind_Code"] == null ? string.Empty : Att.Str(r["Kind_Code"]),
                IsDeduct = Att.Bool(r["Is_Deduct"], true),
                Enabled = Att.Bool(r["BS_Is_Enable"], true),
                SortNo = Att.Int(r["BS_Sort_No"]),
                Remark = r["BS_Remark"] == null ? string.Empty : Att.Str(r["BS_Remark"]),
                CurrentUsage = Att.Int(r["CurrentUsage"]),
                HistoryUsage = Att.Int(r["HistoryUsage"]),
            };
        }

        private static Dictionary<string, object> ToDto(LeaveRow x)
        {
            return new Dictionary<string, object>
            {
                { "kindNo", x.KindNo },
                { "oldKindNo", x.KindNo },
                { "newKindNo", x.KindNo },
                { "kindName", x.KindName },
                { "kindCode", x.KindCode },
                { "isDeduct", x.IsDeduct },
                { "enabled", x.Enabled },
                { "sortNo", x.SortNo },
                { "remark", x.Remark },
                { "currentUsage", x.CurrentUsage },
                { "historyUsage", x.HistoryUsage },
                { "usageCount", x.CurrentUsage + x.HistoryUsage },
                { "hasMonthlyColumn", InMonthlyRange(x.KindNo) },
                { "monthlyColumnText", InMonthlyRange(x.KindNo) ? "J" + x.KindNo.Substring(1) + "_Hour / J" + x.KindNo.Substring(1) + "_Days" : "月报无对应列" },
            };
        }

        public static AttResult List(string keyword, bool? enabled, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                var rows = db.QueryRows(@"
SELECT k.Kind_No, k.Kind_Name, k.Kind_Code, k.Is_Deduct, ISNULL(k.BS_Is_Enable,1) AS BS_Is_Enable, ISNULL(k.BS_Sort_No,0) AS BS_Sort_No, k.BS_Remark,
       (SELECT COUNT(1) FROM dbo.KQ_Leave l WHERE l.Kind_No=k.Kind_No) AS CurrentUsage,
       (SELECT COUNT(1) FROM dbo.KQ_LeaveHistory h WHERE h.Kind_No=k.Kind_No) AS HistoryUsage
  FROM dbo.KQ_LeaveKind k ORDER BY ISNULL(k.BS_Sort_No,0), k.Kind_No").Select(Map).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                if (kw.Length > 0)
                    rows = rows.Where(x => (x.KindNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (x.KindName ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || (x.KindCode ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (enabled.HasValue) rows = rows.Where(x => x.Enabled == enabled.Value).ToList();
                var all = rows.Select(ToDto).ToList();
                var pageItems = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                var occupied = new HashSet<string>(all.Select(x => Att.Str(x["kindNo"])), StringComparer.OrdinalIgnoreCase);
                var suggestions = Enumerable.Range(104, 15).Select(n => "J" + n).Where(c => !occupied.Contains(c)).ToList();
                return AttResult.Success(new { items = pageItems, total = all.Count, page = page, pageSize = pageSize, suggestedKindNo = suggestions.FirstOrDefault(), availableMonthlyNos = suggestions });
            }
        }

        public static AttResult Create(AttLeaveTypeRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(req.KindNo).ToUpperInvariant();
                if (!InMonthlyRange(no)) return AttResult.Fail(400, "40001", "假种编号只能是 J101–J118（编号与考勤月报列一一对应）");
                var name = Att.Trim(req.KindName);
                if (name.Length == 0) return AttResult.Fail(400, "40001", "假种名称不能为空");
                if (Att.DbLen(name) > 10) return AttResult.Fail(400, "40001", "假种名称过长：CS 字段 Kind_Name 为 varchar(10)，最多 5 个汉字");
                var code = Att.Trim(req.KindCode).ToUpperInvariant();
                if (Att.DbLen(code) > 3) return AttResult.Fail(400, "40001", "假种代码最长 3 个字符");
                if (Att.DbLen(Att.Trim(req.Remark)) > 100) return AttResult.Fail(400, "40001", "备注不能超过 100 字节");

                db.Begin();
                try
                {
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_LeaveKind WHERE Kind_No=@no", SqlSession.P("@no", no)) > 0)
                    {
                        db.Rollback();
                        return AttResult.Fail(409, Att.CodeLeaveType, "假种编号[" + no + "]已存在，请更换编号");
                    }
                    db.Exec(@"INSERT INTO dbo.KQ_LeaveKind(Kind_No, Kind_Name, Kind_Code, Is_Deduct, BS_Is_Enable, BS_Sort_No, BS_Remark)
VALUES (@no, @n, @c, @d, @e, @s, @r)",
                        SqlSession.P("@no", no), SqlSession.P("@n", name), SqlSession.P("@c", code.Length == 0 ? (object)DBNull.Value : code),
                        SqlSession.P("@d", req.IsDeduct.HasValue ? (req.IsDeduct.Value ? 1 : 0) : 1),
                        SqlSession.P("@e", req.Enabled.HasValue ? (req.Enabled.Value ? 1 : 0) : 1),
                        SqlSession.P("@s", req.SortNo ?? 0), SqlSession.P("@r", Att.Cut(Att.Trim(req.Remark), 100)));
                    Att.Audit(db, userNo, "leave-type", "create", "KQ_LeaveKind", no, null, no + " " + name + " deduct=" + (req.IsDeduct ?? true), "新增假种");
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    if (ex.Message.IndexOf("PRIMARY", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("UNIQUE", StringComparison.OrdinalIgnoreCase) >= 0)
                        return AttResult.Fail(409, Att.CodeLeaveType, "假种编号[" + no + "]已存在，请更换编号");
                    throw;
                }
                return AttResult.Success(ToDto(LoadOne(db, no)), null, "假种已新增");
            }
        }

        public static AttResult Update(string kindNo, AttLeaveTypeRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(kindNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "假种不存在或已被删除");
                if (req.KindNo != null && Att.Trim(req.KindNo).Length > 0 && !string.Equals(Att.Trim(req.KindNo), no, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(409, Att.CodeLeaveType, "假种编号不可修改；如需变更编号，请停用原假种后新建（避免历史请假悬挂）");

                var name = req.KindName == null ? current.KindName : Att.Trim(req.KindName);
                if (name.Length == 0) return AttResult.Fail(400, "40001", "假种名称不能为空");
                if (Att.DbLen(name) > 10) return AttResult.Fail(400, "40001", "假种名称过长：CS 字段 Kind_Name 为 varchar(10)，最多 5 个汉字");
                var code = req.KindCode == null ? current.KindCode : Att.Trim(req.KindCode).ToUpperInvariant();
                if (Att.DbLen(code) > 3) return AttResult.Fail(400, "40001", "假种代码最长 3 个字符");
                var isDeduct = req.IsDeduct ?? current.IsDeduct;
                var enabled = req.Enabled ?? current.Enabled;
                var sortNo = req.SortNo ?? current.SortNo;
                var remark = req.Remark == null ? current.Remark : Att.Trim(req.Remark);
                if (Att.DbLen(remark) > 100) return AttResult.Fail(400, "40001", "备注不能超过 100 字节");

                db.Begin();
                try
                {
                    var affected = db.Exec(@"UPDATE dbo.KQ_LeaveKind SET Kind_Name=@n, Kind_Code=@c, Is_Deduct=@d, BS_Is_Enable=@e, BS_Sort_No=@s, BS_Remark=@r WHERE Kind_No=@no",
                        SqlSession.P("@n", name), SqlSession.P("@c", code.Length == 0 ? (object)DBNull.Value : code),
                        SqlSession.P("@d", isDeduct ? 1 : 0), SqlSession.P("@e", enabled ? 1 : 0), SqlSession.P("@s", sortNo),
                        SqlSession.P("@r", Att.Cut(remark, 100)), SqlSession.P("@no", no));
                    if (affected != 1) { db.Rollback(); return AttResult.Fail(409, Att.CodeLeaveType, "假种记录已发生变化，请刷新后重试"); }
                    var changes = new List<string>();
                    if (current.KindName != name) changes.Add("Kind_Name:" + current.KindName + "→" + name);
                    if (current.KindCode != code) changes.Add("Kind_Code:" + current.KindCode + "→" + code);
                    if (current.IsDeduct != isDeduct) changes.Add("Is_Deduct:" + current.IsDeduct + "→" + isDeduct);
                    if (current.Enabled != enabled) changes.Add("BS_Is_Enable:" + current.Enabled + "→" + enabled);
                    if (current.SortNo != sortNo) changes.Add("BS_Sort_No:" + current.SortNo + "→" + sortNo);
                    if (current.Remark != remark) changes.Add("BS_Remark:" + current.Remark + "→" + remark);
                    Att.Audit(db, userNo, "leave-type", enabled != current.Enabled ? (enabled ? "enable" : "disable") : "update", "KQ_LeaveKind", no,
                        current.KindName + " deduct=" + current.IsDeduct + " enable=" + current.Enabled + " sort=" + current.SortNo,
                        name + " deduct=" + isDeduct + " enable=" + enabled + " sort=" + sortNo,
                        changes.Count == 0 ? "无变化" : string.Join("; ", changes));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                return AttResult.Success(ToDto(LoadOne(db, no)), null, "假种已保存");
            }
        }

        public static AttResult Usage(string kindNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(kindNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "假种不存在或已被删除");
                var recent = db.QueryRows(@"SELECT TOP 5 Person_ID, Kind_No, Leave_Date, Leave_Hour, Remark FROM dbo.KQ_Leave WHERE Kind_No=@no ORDER BY ID_KEY DESC", SqlSession.P("@no", no))
                    .Select(r => new { personId = Att.Int(r["Person_ID"]), kindNo = Att.Str(r["Kind_No"]), leaveDate = Att.Str(r["Leave_Date"]), leaveHour = r["Leave_Hour"] == null ? 0d : Convert.ToDouble(r["Leave_Hour"], CultureInfo.InvariantCulture), remark = r["Remark"] == null ? null : Att.Str(r["Remark"]) }).ToList();
                var total = current.CurrentUsage + current.HistoryUsage;
                return AttResult.Success(new
                {
                    kindNo = no,
                    kindName = current.KindName,
                    currentCount = current.CurrentUsage,
                    historyCount = current.HistoryUsage,
                    totalCount = total,
                    canDelete = total == 0 && !InMonthlyRange(no),
                    recent = recent,
                    message = InMonthlyRange(no)
                        ? "假种编号 J101–J118 与考勤月报列一一对应，不允许删除；不再使用时请关闭“启用”改为停用"
                        : (total > 0 ? "假种被 " + total + " 条请假记录引用（当前账套 " + current.CurrentUsage + " 条、历史 " + current.HistoryUsage + " 条），禁止删除，建议改为停用" : "未被请假记录引用，可以删除"),
                });
            }
        }

        public static AttResult Delete(string kindNo, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var no = Att.Trim(kindNo).ToUpperInvariant();
                var current = LoadOne(db, no);
                if (current == null) return AttResult.Fail(404, "40401", "假种不存在或已被删除");
                if (InMonthlyRange(no))
                    return AttResult.Fail(409, Att.CodeLeaveType, "假种编号[" + no + "]在 J101–J118 区间内，与考勤月报列一一对应，不允许删除；不再使用时请关闭“启用”改为停用");
                db.Begin();
                try
                {
                    // 事务内复核引用，防止检查与删除间插入请假记录
                    var cur = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Leave WITH (UPDLOCK, HOLDLOCK) WHERE Kind_No=@no", SqlSession.P("@no", no));
                    var his = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_LeaveHistory WITH (UPDLOCK, HOLDLOCK) WHERE Kind_No=@no", SqlSession.P("@no", no));
                    if (cur + his > 0)
                    {
                        db.Rollback();
                        return AttResult.Fail(409, Att.CodeLeaveType, "假种[" + no + " " + current.KindName + "]被 " + (cur + his) + " 条请假记录引用（当前账套 " + cur + " 条、历史 " + his + " 条），禁止删除，建议改为停用",
                            new { currentCount = cur, historyCount = his, totalCount = cur + his });
                    }
                    var affected = db.Exec("DELETE FROM dbo.KQ_LeaveKind WHERE Kind_No=@no", SqlSession.P("@no", no));
                    if (affected == 0)
                    {
                        db.Rollback();
                        return AttResult.Success(new { kindNo = no, message = "记录已不存在" }, null, "记录已不存在");
                    }
                    Att.Audit(db, userNo, "leave-type", "delete", "KQ_LeaveKind", no, no + " " + current.KindName + " code=" + current.KindCode + " deduct=" + current.IsDeduct, null, "删除假种（无引用）");
                    db.Commit();
                    return AttResult.Success(new { kindNo = no, message = "假种已删除" }, null, "假种已删除");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }
    }
}

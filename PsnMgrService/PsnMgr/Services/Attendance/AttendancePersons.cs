using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>人员考勤信息：读写 KQ_Person 与 BS_KqPersonLog；人员是否参与考勤由 KQ_pd_SynchronizePerson 决定。</summary>
    public static class AttendancePersons
    {
        private const string LockSync = "KQ.Person.Sync";

        private class PersonRow
        {
            public int PersonId { get; set; }
            public string ClassNo { get; set; }
            public int? WorktimeMode { get; set; }
            public int? OvertimeMode { get; set; }
            public int? RestMode { get; set; }
            public string RestDays { get; set; }
            public bool IsHolidayAsWorkTime { get; set; }
            public bool IsOverTimeAsWorkTime { get; set; }
            public int PersonState { get; set; }
            public string Remark { get; set; }
            public string UserNo { get; set; }
            public DateTime? UpdateDate { get; set; }
            public string BsRemark { get; set; }
            public string PersonNo { get; set; }
            public string PersonName { get; set; }
            public int DeptId { get; set; }
            public string DeptName { get; set; }
            public string CardNo { get; set; }
            public string ClassName { get; set; }
            public string ClassType { get; set; }
        }

        private const string SqlSelectPersons = @"
SELECT p.Person_ID, p.Class_No, p.Worktime_Mode, p.Overtime_Mode, p.Rest_Mode, p.Rest_Days, p.IsHolidayAsWorkTime, p.IsOverTimeAsWorkTime,
       p.Person_State, p.Remark, p.User_No, p.Update_Date, p.BS_Remark,
       sp.Person_No, sp.Person_Name, ISNULL(sp.Dept_ID,0) AS Dept_ID, d.Dept_Name, sp.Card_No, c.Class_Name, c.Class_Type
  FROM dbo.KQ_Person p
  LEFT JOIN dbo.ST_Person sp ON sp.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = sp.Dept_ID
  LEFT JOIN dbo.V_KQClassInfo c ON c.Class_No = p.Class_No";

        private static PersonRow Map(Dictionary<string, object> r)
        {
            return new PersonRow
            {
                PersonId = Att.Int(r["Person_ID"]),
                ClassNo = r["Class_No"] == null ? string.Empty : Att.Str(r["Class_No"]),
                WorktimeMode = Att.NInt(r["Worktime_Mode"]),
                OvertimeMode = Att.NInt(r["Overtime_Mode"]),
                RestMode = Att.NInt(r["Rest_Mode"]),
                RestDays = r["Rest_Days"] == null ? null : Att.Str(r["Rest_Days"]),
                IsHolidayAsWorkTime = Att.Bool(r["IsHolidayAsWorkTime"], false),
                IsOverTimeAsWorkTime = Att.Bool(r["IsOverTimeAsWorkTime"], false),
                PersonState = Att.Int(r["Person_State"]),
                Remark = r["Remark"] == null ? null : Att.Str(r["Remark"]),
                UserNo = r["User_No"] == null ? null : Att.Str(r["User_No"]),
                UpdateDate = r["Update_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Update_Date"]),
                BsRemark = r["BS_Remark"] == null ? null : Att.Str(r["BS_Remark"]),
                PersonNo = r["Person_No"] == null ? string.Empty : Att.Str(r["Person_No"]),
                PersonName = r["Person_Name"] == null ? string.Empty : Att.Str(r["Person_Name"]),
                DeptId = Att.Int(r["Dept_ID"]),
                DeptName = r["Dept_Name"] == null ? string.Empty : Att.Str(r["Dept_Name"]),
                CardNo = r["Card_No"] == null ? string.Empty : Att.Str(r["Card_No"]),
                ClassName = r["Class_Name"] == null ? string.Empty : Att.Str(r["Class_Name"]),
                ClassType = r["Class_Type"] == null ? string.Empty : Att.Str(r["Class_Type"]),
            };
        }

        private static List<PersonRow> LoadAll(SqlSession db)
        {
            return db.QueryRows(SqlSelectPersons + " ORDER BY p.Person_ID").Select(Map).ToList();
        }

        private static PersonRow LoadOne(SqlSession db, int personId)
        {
            var r = db.QuerySingleRow(SqlSelectPersons + " WHERE p.Person_ID=@id", SqlSession.P("@id", personId));
            return r == null ? null : Map(r);
        }

        private static string DateText(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) : null;
        }

        /// <summary>
        /// 考勤/加班/休息方式下拉：照搬 CS 固定文案（uConstKQ.pas 的 sCheckKind / sOverTimeType / sRestKind）。
        /// 不再依赖 BS_SysConfig 的 Kq.Mode.* —— 现场库通常没有这些配置，会导致前端显示"未配置名称"。
        /// </summary>
        private static List<object> ModeOptions(params string[] labels)
        {
            var list = new List<object>();
            for (var i = 0; i < labels.Length; i++)
            {
                list.Add(new { value = i + 1, label = labels[i], text = labels[i] });
            }
            return list;
        }

        private static object ToDto(PersonRow p)
        {
            return new
            {
                personId = p.PersonId,
                personNo = p.PersonNo,
                personName = p.PersonName,
                deptId = p.DeptId,
                deptName = p.DeptName,
                cardNo = p.CardNo,
                classNo = p.ClassNo ?? string.Empty,
                className = p.ClassName ?? string.Empty,
                classType = p.ClassType ?? string.Empty,
                worktimeMode = p.WorktimeMode,
                overtimeMode = p.OvertimeMode,
                restMode = p.RestMode,
                restDays = p.RestDays ?? string.Empty,
                isHolidayAsWorkTime = p.IsHolidayAsWorkTime,
                isOverTimeAsWorkTime = p.IsOverTimeAsWorkTime,
                personState = p.PersonState,
                stateText = p.PersonState == 0 ? "正常" : "停用",
                remark = p.Remark,
                bsRemark = p.BsRemark,
                userNo = p.UserNo,
                updateDate = DateText(p.UpdateDate),
            };
        }

        /// <summary>部门树节点（含人数），字段对齐前端 CardDeptNode。</summary>
        private class DeptTreeNode
        {
            public int deptId { get; set; }
            public string deptName { get; set; }
            public int? parentId { get; set; }
            public string deptNo { get; set; }
            public int personCount { get; set; }
            public int? sortNo { get; set; }
            public string deptType { get; set; }
            public bool isDel { get; set; }
            public int activeDirect { get; set; }
            public int activeCount { get; set; }
            public int level { get; set; }
        }

        /// <summary>
        /// 部门树（与卡务中心同款）：带本部门在册人数与含下级人数，供人员考勤信息页左侧树显示。
        /// 人数口径与卡务中心一致：ST_Person 未删除人员，按部门编号前缀累加到所有上级。
        /// </summary>
        internal static List<object> DepartmentList(SqlSession db)
        {
            var rows = db.QueryRows(@"SELECT Dept_ID, Dept_Name, BS_Parent_ID, Dept_No, ISNULL(Dept_Total,0) AS Dept_Total,
                                             BS_Sort_No, BS_Dept_Type, ISNULL(Is_Del,0) AS Is_Del
                                      FROM dbo.ST_Department ORDER BY ISNULL(BS_Sort_No, 2147483647), Dept_No")
                .Select(r => new DeptTreeNode
                {
                    deptId = Att.Int(r["Dept_ID"]),
                    deptName = Att.Str(r["Dept_Name"]),
                    parentId = Att.NInt(r["BS_Parent_ID"]),
                    deptNo = Att.Str(r["Dept_No"]),
                    personCount = Att.Int(r["Dept_Total"]),
                    sortNo = Att.NInt(r["BS_Sort_No"]),
                    deptType = Att.Str(r["BS_Dept_Type"]),
                    isDel = Att.Bool(r["Is_Del"], false),
                    level = BsOrg.GetLevel(Att.Str(r["Dept_No"])),
                }).ToList();

            var byNo = rows.Where(r => !string.IsNullOrWhiteSpace(r.deptNo))
                .GroupBy(r => r.deptNo.Trim()).ToDictionary(g => g.Key, g => g.First());
            var byId = rows.GroupBy(r => r.deptId).ToDictionary(g => g.Key, g => g.First());
            // 父级按部门编号推导，避免 BS_Parent_ID 未维护时树断裂（与卡务中心一致）
            foreach (var r in rows)
            {
                var parentNo = BsOrg.GetParentNo(r.deptNo);
                if (parentNo != null && byNo.TryGetValue(parentNo, out var parent)) r.parentId = parent.deptId;
            }

            var counts = db.QueryRows("SELECT Dept_ID, COUNT(1) AS cnt FROM dbo.ST_Person WHERE ISNULL(Is_Del,0)=0 GROUP BY Dept_ID");
            foreach (var c in counts)
            {
                var id = Att.Int(c["Dept_ID"]);
                var cnt = Att.Int(c["cnt"]);
                if (!byId.TryGetValue(id, out var dept)) continue;
                dept.activeDirect += cnt;
                dept.activeCount += cnt;
                foreach (var ancestorNo in BsOrg.GetAncestorNos(dept.deptNo))
                    if (byNo.TryGetValue(ancestorNo, out var ancestor)) ancestor.activeCount += cnt;
            }
            return rows.Cast<object>().ToList();
        }

        private static HashSet<int> DeptSubtree(SqlSession db, int deptId)
        {
            var depts = db.QueryRows("SELECT Dept_ID, BS_Parent_ID FROM dbo.ST_Department")
                .Select(r => new { Id = Att.Int(r["Dept_ID"]), Parent = Att.NInt(r["BS_Parent_ID"]) }).ToList();
            var children = depts.GroupBy(d => d.Parent ?? 0).ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());
            var set = new HashSet<int>();
            var queue = new Queue<int>();
            queue.Enqueue(deptId); set.Add(deptId);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                List<int> list;
                if (!children.TryGetValue(current, out list)) continue;
                foreach (var child in list) if (set.Add(child)) queue.Enqueue(child);
            }
            return set;
        }

        private static string LastSyncTime(SqlSession db)
        {
            var value = db.Scalar("SELECT TOP 1 CONVERT(varchar(19), Opt_Time, 120) FROM dbo.BS_OperLog WHERE Module='attendance-person' AND Action='sync' ORDER BY ID_KEY DESC");
            return value == null ? null : Att.Str(value);
        }

        public static AttResult List(int? deptId, string keyword, string classNo, int? state, bool? unassigned, bool includeDisabled, int page, int pageSize, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(2000, pageSize <= 0 ? 20 : pageSize));
                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                var all = LoadAll(db).Where(p => Att.InScope(p.DeptId, allowed, unrestricted)).ToList();
                var deptSet = deptId.HasValue && deptId.Value > 0 ? DeptSubtree(db, deptId.Value) : null;
                var kw = (keyword ?? string.Empty).Trim();
                var cn = (classNo ?? string.Empty).Trim();
                var filtered = all.Where(p =>
                {
                    if (deptSet != null && !deptSet.Contains(p.DeptId)) return false;
                    if (!includeDisabled)
                    {
                        if (state.HasValue) { if (p.PersonState != state.Value) return false; }
                        else if (p.PersonState != 0) return false;
                    }
                    else if (state.HasValue && p.PersonState != state.Value) return false;
                    if (cn.Length > 0 && !string.Equals(p.ClassNo ?? string.Empty, cn, StringComparison.OrdinalIgnoreCase)) return false;
                    if (unassigned.HasValue && ((p.ClassNo ?? string.Empty).Length == 0) != unassigned.Value) return false;
                    if (kw.Length > 0)
                    {
                        var hit = (p.PersonNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                            || (p.PersonName ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                            || (p.CardNo ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!hit) return false;
                    }
                    return true;
                }).ToList();
                var pendingValue = db.Scalar("SELECT Update_State1 FROM dbo.ST_SubSystem WHERE System_No='KQ'");
                return AttResult.Success(new
                {
                    items = filtered.Skip((page - 1) * pageSize).Take(pageSize).Select(ToDto).ToList(),
                    total = filtered.Count,
                    page = page,
                    pageSize = pageSize,
                    summary = new
                    {
                        activeCount = filtered.Count(p => p.PersonState == 0),
                        disabledCount = filtered.Count(p => p.PersonState == 1),
                        unassignedCount = filtered.Count(p => p.PersonState == 0 && (p.ClassNo ?? string.Empty).Length == 0),
                    },
                    modeOptions = new
                    {
                        worktime = ModeOptions("按班次刷卡", "一天任刷一次卡", "只计算刷卡时间", "免刷卡正常出勤"),
                        overtime = ModeOptions("电脑自动计算加班", "手工计算加班", "必须加班否则旷工", "休息日不加班", "不算加班", "加班必须申请"),
                        rest = ModeOptions("按星期休息", "按日期休息"),
                    },
                    departments = DepartmentList(db),
                    scopeRestricted = !unrestricted,
                    allowedDeptCount = unrestricted ? (int?)null : allowed.Count,
                    pendingSync = pendingValue != null && Att.Int(pendingValue) == 0,
                    lastSyncTime = LastSyncTime(db),
                });
            }
        }

        private static bool ClassExists(SqlSession db, string classNo)
        {
            return db.ScalarInt("SELECT COUNT(1) FROM dbo.V_KQClassInfo WHERE Class_No=@c", SqlSession.P("@c", classNo)) > 0;
        }

        /// <summary>休息日格式校验：Rest_Mode=1 为星期 1–7 逗号列表；Rest_Mode=2 为 yyyy-MM-dd 逗号列表。</summary>
        private static bool NormalizeRestDays(int restMode, string raw, out string normalized, out string error)
        {
            normalized = string.Empty; error = null;
            var parts = (raw ?? string.Empty).Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (parts.Count == 0) return true;
            if (restMode == 1)
            {
                var days = new List<int>();
                foreach (var part in parts)
                {
                    int d;
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out d) || d < 1 || d > 7)
                    { error = "休息日格式非法：按星期模式应为 1–7 的逗号列表（如 6,7）"; return false; }
                    if (!days.Contains(d)) days.Add(d);
                }
                normalized = string.Join(",", days.OrderBy(d => d));
            }
            else if (restMode == 2)
            {
                var dates = new List<DateTime>();
                foreach (var part in parts)
                {
                    DateTime d;
                    if (!Att.IsDate(part, out d)) { error = "休息日格式非法：按日期模式应为 yyyy-MM-dd 的逗号列表"; return false; }
                    if (!dates.Contains(d)) dates.Add(d);
                }
                normalized = string.Join(",", dates.OrderBy(d => d).Select(Att.DateText));
            }
            else
            {
                error = "休息方式编码越界（仅允许 1–2）";
                return false;
            }
            if (Att.DbLen(normalized) > 40) { error = "休息日内容过长：KQ_Person.Rest_Days 为 varchar(40)，请减少条目"; return false; }
            return true;
        }

        private static string PersonValueText(string field, object value)
        {
            if (value == null) return string.Empty;
            if (value is bool) return (bool)value ? "1" : "0";
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public static AttResult Update(int personId, AttPersonUpdateRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = LoadOne(db, personId);
                if (current == null) return AttResult.Fail(404, "40401", "人员考勤资料不存在");
                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                if (!Att.InScope(current.DeptId, allowed, unrestricted)) return AttResult.Fail(403, Att.CodeOutOfScope, "该人员超出您的数据范围，不能修改");
                if (current.PersonState == 1)
                    return AttResult.Fail(409, Att.CodePerson, "停用人员不允许修改考勤资料；请先在卡务中心恢复子系统权限与卡/指纹并执行“同步考勤人员”");

                if (!string.IsNullOrWhiteSpace(req.UpdateDate))
                {
                    DateTime expected;
                    if (!DateTime.TryParse(req.UpdateDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out expected)
                        || !current.UpdateDate.HasValue || Math.Abs((expected - current.UpdateDate.Value).TotalMilliseconds) > 1)
                        return AttResult.Fail(409, Att.CodePerson, "人员考勤资料已被他人修改，请刷新后重试");
                }

                var classNo = req.ClassNo == null ? current.ClassNo ?? string.Empty : req.ClassNo.Trim();
                if (classNo.Length > 0 && !ClassExists(db, classNo)) return AttResult.Fail(409, Att.CodePerson, "班次[" + classNo + "]不存在，请重新选择班次");
                var worktime = req.WorktimeMode ?? current.WorktimeMode ?? 1;
                var overtime = req.OvertimeMode ?? current.OvertimeMode ?? 1;
                var restMode = req.RestMode ?? current.RestMode ?? 1;
                if (worktime < 1 || worktime > 4) return AttResult.Fail(400, Att.CodeParam, "考勤（上班）方式编码越界，仅允许 1–4");
                if (overtime < 1 || overtime > 6) return AttResult.Fail(400, Att.CodeParam, "加班方式编码越界，仅允许 1–6");
                if (restMode != 1 && restMode != 2) return AttResult.Fail(400, Att.CodeParam, "休息方式编码越界，仅允许 1–2");
                var rawRest = req.RestDays == null ? current.RestDays : req.RestDays;
                string restDays, restError;
                if (!NormalizeRestDays(restMode, rawRest, out restDays, out restError))
                    return AttResult.Fail(400, restError.IndexOf("越界", StringComparison.Ordinal) >= 0 ? Att.CodeParam : "40001", restError);
                var holidayWork = req.IsHolidayAsWorkTime ?? current.IsHolidayAsWorkTime;
                var overtimeWork = req.IsOverTimeAsWorkTime ?? current.IsOverTimeAsWorkTime;
                var bsRemark = req.BsRemark == null ? current.BsRemark : req.BsRemark.Trim();
                if (Att.DbLen(bsRemark ?? string.Empty) > 100) return AttResult.Fail(400, "40001", "BS 备注不能超过 100 字节");

                var fields = new List<string>();
                if ((current.ClassNo ?? string.Empty) != classNo) fields.Add("ClassNo");
                if ((current.WorktimeMode ?? 1) != worktime) fields.Add("WorktimeMode");
                if ((current.OvertimeMode ?? 1) != overtime) fields.Add("OvertimeMode");
                if ((current.RestMode ?? 1) != restMode) fields.Add("RestMode");
                if ((current.RestDays ?? string.Empty) != restDays) fields.Add("RestDays");
                if (current.IsHolidayAsWorkTime != holidayWork) fields.Add("IsHolidayAsWorkTime");
                if (current.IsOverTimeAsWorkTime != overtimeWork) fields.Add("IsOverTimeAsWorkTime");
                if ((current.BsRemark ?? string.Empty) != (bsRemark ?? string.Empty)) fields.Add("BsRemark");
                if (fields.Count == 0) return AttResult.Success(ToDto(current), null, "没有变化");

                db.Begin();
                try
                {
                    var affected = db.Exec(@"UPDATE dbo.KQ_Person SET Class_No=@c, Worktime_Mode=@w, Overtime_Mode=@o, Rest_Mode=@r, Rest_Days=@rd,
 IsHolidayAsWorkTime=@h, IsOverTimeAsWorkTime=@ow, BS_Remark=@br, User_No=@u, Update_Date=GETDATE()
 WHERE Person_ID=@id AND Person_State=0",
                        SqlSession.P("@c", classNo), SqlSession.P("@w", worktime), SqlSession.P("@o", overtime), SqlSession.P("@r", restMode),
                        SqlSession.P("@rd", restDays.Length == 0 ? (object)DBNull.Value : restDays),
                        SqlSession.P("@h", holidayWork ? 1 : 0), SqlSession.P("@ow", overtimeWork ? 1 : 0),
                        SqlSession.P("@br", string.IsNullOrEmpty(bsRemark) ? (object)DBNull.Value : bsRemark),
                        SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@id", personId));
                    if (affected != 1) { db.Rollback(); return AttResult.Fail(409, Att.CodePerson, "人员状态或资料已变化，请刷新后重试"); }
                    var oldText = "ClassNo=" + (current.ClassNo ?? "") + ";WorktimeMode=" + (current.WorktimeMode ?? 0) + ";OvertimeMode=" + (current.OvertimeMode ?? 0)
                        + ";RestMode=" + (current.RestMode ?? 0) + ";RestDays=" + (current.RestDays ?? "") + ";IsHolidayAsWorkTime=" + (current.IsHolidayAsWorkTime ? 1 : 0)
                        + ";IsOverTimeAsWorkTime=" + (current.IsOverTimeAsWorkTime ? 1 : 0) + ";BsRemark=" + (current.BsRemark ?? "");
                    var newText = "ClassNo=" + classNo + ";WorktimeMode=" + worktime + ";OvertimeMode=" + overtime + ";RestMode=" + restMode
                        + ";RestDays=" + restDays + ";IsHolidayAsWorkTime=" + (holidayWork ? 1 : 0) + ";IsOverTimeAsWorkTime=" + (overtimeWork ? 1 : 0) + ";BsRemark=" + (bsRemark ?? "");
                    Att.PersonLog(db, personId, 1, string.Join(",", fields), oldText, newText, userNo, "单人编辑考勤资料");
                    Att.Audit(db, userNo, "person", "update", "KQ_Person", personId.ToString(CultureInfo.InvariantCulture), oldText, newText,
                        (current.PersonName ?? "") + " 变更字段：" + string.Join(",", fields));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                return AttResult.Success(ToDto(LoadOne(db, personId)), null, "人员考勤资料已保存");
            }
        }

        public static AttResult BatchUpdate(AttPersonBatchRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            var ids = (req.PersonIds ?? new List<int>()).Distinct().ToList();
            if (ids.Count == 0) return AttResult.Fail(400, "40001", "请至少选择一名人员");
            if (ids.Count > 2000) return AttResult.Fail(409, Att.CodePerson, "单次批量修改最多 2000 人（当前 " + ids.Count + " 人），请缩小范围");
            var rawFields = (req.Fields ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList();
            if (rawFields.Count == 0) return AttResult.Fail(400, "40001", "请至少勾选一个要修改的字段（未勾选字段不会写入）");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in rawFields)
            {
                var key = f.ToLowerInvariant().Replace("_", string.Empty);
                if (key == "classno") map["ClassNo"] = "ClassNo";
                else if (key == "worktimemode") map["WorktimeMode"] = "WorktimeMode";
                else if (key == "overtimemode") map["OvertimeMode"] = "OvertimeMode";
                else if (key == "restmode") map["RestMode"] = "RestMode";
                else if (key == "restdays") map["RestDays"] = "RestDays";
                else if (key == "isholidayasworktime") map["IsHolidayAsWorkTime"] = "IsHolidayAsWorkTime";
                else if (key == "isovertimeasworktime") map["IsOverTimeAsWorkTime"] = "IsOverTimeAsWorkTime";
                else if (key == "bsremark" || key == "remark") map["BsRemark"] = "BsRemark";
                else return AttResult.Fail(400, "40001", "不支持的批量字段：" + f);
            }
            var fields = map.Values.ToList();

            using (var db = SqlAccess.Open())
            {
                if (fields.Contains("ClassNo"))
                {
                    var cno = (req.ClassNo ?? string.Empty).Trim();
                    if (cno.Length > 0 && !ClassExists(db, cno)) return AttResult.Fail(409, Att.CodePerson, "班次[" + cno + "]不存在，请重新选择班次");
                }
                if (fields.Contains("WorktimeMode") && (!req.WorktimeMode.HasValue || req.WorktimeMode.Value < 1 || req.WorktimeMode.Value > 4))
                    return AttResult.Fail(400, Att.CodeParam, "考勤（上班）方式编码越界，仅允许 1–4");
                if (fields.Contains("OvertimeMode") && (!req.OvertimeMode.HasValue || req.OvertimeMode.Value < 1 || req.OvertimeMode.Value > 6))
                    return AttResult.Fail(400, Att.CodeParam, "加班方式编码越界，仅允许 1–6");
                if (fields.Contains("RestMode") && (!req.RestMode.HasValue || (req.RestMode.Value != 1 && req.RestMode.Value != 2)))
                    return AttResult.Fail(400, Att.CodeParam, "休息方式编码越界，仅允许 1–2");
                if (fields.Contains("BsRemark") && Att.DbLen((req.BsRemark ?? string.Empty).Trim()) > 100)
                    return AttResult.Fail(400, "40001", "BS 备注不能超过 100 字节");

                bool unrestricted;
                var allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
                var all = LoadAll(db);
                var mapById = all.ToDictionary(p => p.PersonId);
                var missing = ids.Where(id => !mapById.ContainsKey(id)).ToList();
                if (missing.Count > 0) return AttResult.Fail(409, Att.CodePerson, "以下人员不存在：" + string.Join(",", missing.Take(10)));
                var selected = ids.Select(id => mapById[id]).ToList();
                var outScope = selected.Where(p => !Att.InScope(p.DeptId, allowed, unrestricted)).ToList();
                if (outScope.Count > 0) return AttResult.Fail(403, Att.CodeOutOfScope, "所选人员中有 " + outScope.Count + " 人超出您的数据范围，不能批量修改");
                var disabled = selected.Where(p => p.PersonState != 0).ToList();
                if (disabled.Count > 0)
                    return AttResult.Fail(409, Att.CodePerson, "以下人员已停用，不能修改考勤资料：" + string.Join("、", disabled.Take(10).Select(p => (p.PersonName ?? "") + "(" + p.PersonId + ")")) + (disabled.Count > 10 ? " 等 " + disabled.Count + " 人" : string.Empty));

                // 预计算每人更新后的字段值；任一人校验失败整批不写
                var plans = new List<Dictionary<string, object>>();
                var errors = new List<string>();
                foreach (var p in selected)
                {
                    var plan = new Dictionary<string, object>();
                    if (fields.Contains("ClassNo")) plan["Class_No"] = (req.ClassNo ?? string.Empty).Trim();
                    if (fields.Contains("WorktimeMode")) plan["Worktime_Mode"] = req.WorktimeMode.Value;
                    if (fields.Contains("OvertimeMode")) plan["Overtime_Mode"] = req.OvertimeMode.Value;
                    var targetRestMode = fields.Contains("RestMode") ? req.RestMode.Value : (p.RestMode ?? 1);
                    if (fields.Contains("RestMode")) plan["Rest_Mode"] = targetRestMode;
                    if (fields.Contains("RestDays") || fields.Contains("RestMode"))
                    {
                        var rawDays = fields.Contains("RestDays") ? req.RestDays : p.RestDays;
                        string normalized, err;
                        if (!NormalizeRestDays(targetRestMode, rawDays, out normalized, out err))
                        {
                            errors.Add((p.PersonName ?? ("人员" + p.PersonId)) + "：" + err);
                        }
                        else if (fields.Contains("RestDays")) plan["Rest_Days"] = normalized.Length == 0 ? (object)DBNull.Value : normalized;
                        else if ((p.RestDays ?? string.Empty) != normalized) plan["Rest_Days"] = normalized.Length == 0 ? (object)DBNull.Value : normalized;
                    }
                    if (fields.Contains("IsHolidayAsWorkTime")) plan["IsHolidayAsWorkTime"] = req.IsHolidayAsWorkTime ?? false ? 1 : 0;
                    if (fields.Contains("IsOverTimeAsWorkTime")) plan["IsOverTimeAsWorkTime"] = req.IsOverTimeAsWorkTime ?? false ? 1 : 0;
                    if (fields.Contains("BsRemark")) plan["BS_Remark"] = string.IsNullOrEmpty((req.BsRemark ?? string.Empty).Trim()) ? (object)DBNull.Value : (req.BsRemark ?? string.Empty).Trim();
                    plans.Add(plan);
                }
                if (errors.Count > 0) return AttResult.Fail(400, "40001", string.Join("；", errors.Take(3)));

                var updated = 0;
                db.Begin();
                try
                {
                    for (var i = 0; i < selected.Count; i++)
                    {
                        var p = selected[i];
                        var plan = plans[i];
                        if (plan.Count == 0) continue;
                        var sets = plan.Keys.Select(k => "[" + k + "]=@" + k).ToList();
                        sets.Add("User_No=@UserNo");
                        sets.Add("Update_Date=GETDATE()");
                        var sql = "UPDATE dbo.KQ_Person SET " + string.Join(", ", sets) + " WHERE Person_ID=@PersonId AND Person_State=0";
                        var ps = new Dictionary<string, object>();
                        ps["@PersonId"] = p.PersonId;
                        ps["@UserNo"] = Att.Cut(userNo, 20);
                        foreach (var kv in plan) ps["@" + kv.Key] = kv.Value ?? (object)DBNull.Value;
                        var affected = db.Exec(sql, ps);
                        if (affected != 1) throw new InvalidOperationException("人员 " + p.PersonName + "(" + p.PersonId + ") 状态已变化，批量修改整体回滚");

                        var oldParts = new List<string>();
                        var newParts = new List<string>();
                        foreach (var fname in fields)
                        {
                            switch (fname)
                            {
                                case "ClassNo":
                                    if ((p.ClassNo ?? string.Empty) != Att.Str(plan["Class_No"])) { oldParts.Add("ClassNo=" + (p.ClassNo ?? "")); newParts.Add("ClassNo=" + Att.Str(plan["Class_No"])); }
                                    break;
                                case "WorktimeMode":
                                    if ((p.WorktimeMode ?? 1) != Convert.ToInt32(plan["Worktime_Mode"])) { oldParts.Add("WorktimeMode=" + (p.WorktimeMode ?? 0)); newParts.Add("WorktimeMode=" + plan["Worktime_Mode"]); }
                                    break;
                                case "OvertimeMode":
                                    if ((p.OvertimeMode ?? 1) != Convert.ToInt32(plan["Overtime_Mode"])) { oldParts.Add("OvertimeMode=" + (p.OvertimeMode ?? 0)); newParts.Add("OvertimeMode=" + plan["Overtime_Mode"]); }
                                    break;
                                case "RestMode":
                                    if ((p.RestMode ?? 1) != Convert.ToInt32(plan["Rest_Mode"])) { oldParts.Add("RestMode=" + (p.RestMode ?? 0)); newParts.Add("RestMode=" + plan["Rest_Mode"]); }
                                    break;
                                case "RestDays":
                                    if ((p.RestDays ?? string.Empty) != (plan.ContainsKey("Rest_Days") ? Att.Str(plan["Rest_Days"]) : (p.RestDays ?? ""))) { oldParts.Add("RestDays=" + (p.RestDays ?? "")); newParts.Add("RestDays=" + (plan.ContainsKey("Rest_Days") ? Att.Str(plan["Rest_Days"]) : (p.RestDays ?? ""))); }
                                    break;
                                case "IsHolidayAsWorkTime":
                                    if (p.IsHolidayAsWorkTime != ((req.IsHolidayAsWorkTime ?? false))) { oldParts.Add("IsHolidayAsWorkTime=" + (p.IsHolidayAsWorkTime ? 1 : 0)); newParts.Add("IsHolidayAsWorkTime=" + ((req.IsHolidayAsWorkTime ?? false) ? 1 : 0)); }
                                    break;
                                case "IsOverTimeAsWorkTime":
                                    if (p.IsOverTimeAsWorkTime != ((req.IsOverTimeAsWorkTime ?? false))) { oldParts.Add("IsOverTimeAsWorkTime=" + (p.IsOverTimeAsWorkTime ? 1 : 0)); newParts.Add("IsOverTimeAsWorkTime=" + ((req.IsOverTimeAsWorkTime ?? false) ? 1 : 0)); }
                                    break;
                                case "BsRemark":
                                    if ((p.BsRemark ?? string.Empty) != (req.BsRemark ?? string.Empty).Trim()) { oldParts.Add("BsRemark=" + (p.BsRemark ?? "")); newParts.Add("BsRemark=" + (req.BsRemark ?? "").Trim()); }
                                    break;
                            }
                        }
                        if (oldParts.Count > 0)
                            Att.PersonLog(db, p.PersonId, 2, string.Join(",", oldParts.Select(x => x.Split('=')[0])), string.Join(";", oldParts), string.Join(";", newParts), userNo, "批量修改考勤资料");
                        updated++;
                    }
                    Att.Audit(db, userNo, "person", "batch-update", "KQ_Person", string.Join(",", ids.Take(30)),
                        "count=" + selected.Count, "fields=" + string.Join(",", fields), "批量修改 " + updated + " 人，字段：" + string.Join(",", fields));
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    return AttResult.Fail(409, Att.CodePerson, "批量修改失败，已整体回滚：" + ex.Message);
                }
                return AttResult.Success(new
                {
                    updated = updated,
                    skipped = 0,
                    fields = fields,
                    message = "已批量修改 " + updated + " 人，字段：" + string.Join("、", fields),
                });
            }
        }

        public static AttResult Sync(AttPersonSyncRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                if (!Att.TryAppLock(db, LockSync, 0))
                    return AttResult.Fail(409, Att.CodePerson, "考勤人员同步正在执行，请稍后重试");
                try
                {
                    var before = LoadAll(db);
                    var beforeMap = before.ToDictionary(p => p.PersonId);
                    int flag;
                    db.Begin();
                    try
                    {
                        var raw = db.Scalar("EXEC dbo.KQ_pd_SynchronizePerson @SystemNo='KQ', @UserNo=@u", SqlSession.P("@u", Att.Cut(userNo, 40)));
                        flag = raw == null ? 0 : Att.Int(raw, 0);
                        var after = LoadAll(db);
                        var afterMap = after.ToDictionary(p => p.PersonId);
                        var inserted = after.Where(p => !beforeMap.ContainsKey(p.PersonId)).ToList();
                        var stopped = new List<PersonRow>();
                        var restored = new List<PersonRow>();
                        foreach (var p in after)
                        {
                            PersonRow old;
                            if (!beforeMap.TryGetValue(p.PersonId, out old)) continue;
                            if (old.PersonState == 0 && p.PersonState == 1) stopped.Add(p);
                            if (old.PersonState == 1 && p.PersonState == 0) restored.Add(p);
                        }
                        foreach (var p in inserted)
                            Att.PersonLog(db, p.PersonId, 3, "Person_State,Class_No", null, "Person_State=" + p.PersonState + ";Class_No=" + (p.ClassNo ?? ""), userNo, "同步考勤人员：新增");
                        foreach (var p in stopped)
                        {
                            var old = beforeMap[p.PersonId];
                            Att.PersonLog(db, p.PersonId, 3, "Person_State", "Person_State=" + old.PersonState, "Person_State=" + p.PersonState, userNo, "同步考勤人员：停用");
                        }
                        foreach (var p in restored)
                        {
                            var old = beforeMap[p.PersonId];
                            Att.PersonLog(db, p.PersonId, 3, "Person_State", "Person_State=" + old.PersonState, "Person_State=" + p.PersonState, userNo, "同步考勤人员：恢复");
                        }
                        var msg = (flag == 1 ? "无待同步变更（Update_State1=1，已跳过）" : "同步完成") + "：新增 " + inserted.Count + "，停用 " + stopped.Count + "，恢复 " + restored.Count;
                        Att.Audit(db, userNo, "person", "sync", "KQ_Person", "KQ",
                            "total=" + before.Count + ";state0=" + before.Count(p => p.PersonState == 0) + ";state1=" + before.Count(p => p.PersonState == 1),
                            "inserted=" + inserted.Count + ";stopped=" + stopped.Count + ";restored=" + restored.Count + ";total=" + after.Count + ";state0=" + after.Count(p => p.PersonState == 0) + ";state1=" + after.Count(p => p.PersonState == 1),
                            msg);
                        db.Commit();
                        return AttResult.Success(new
                        {
                            synced = flag != 1,
                            skipped = flag == 1,
                            flag = flag,
                            inserted = inserted.Count,
                            stopped = stopped.Count,
                            restored = restored.Count,
                            changed = inserted.Count + stopped.Count + restored.Count,
                            total = after.Count,
                            state0 = after.Count(p => p.PersonState == 0),
                            state1 = after.Count(p => p.PersonState == 1),
                            syncTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                            message = msg,
                            insertedPersons = inserted.Take(100).Select(p => new { personId = p.PersonId, personName = p.PersonName }).ToList(),
                            stoppedPersons = stopped.Take(100).Select(p => new { personId = p.PersonId, personName = p.PersonName }).ToList(),
                            restoredPersons = restored.Take(100).Select(p => new { personId = p.PersonId, personName = p.PersonName }).ToList(),
                        });
                    }
                    catch
                    {
                        db.Rollback();
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockSync);
                }
            }
        }

        public static AttResult SyncStatus()
        {
            using (var db = SqlAccess.Open())
            {
                var flagRaw = db.Scalar("SELECT Update_State1 FROM dbo.ST_SubSystem WHERE System_No='KQ'");
                var last = db.QuerySingleRow(@"SELECT TOP 1 CONVERT(varchar(19), Opt_Time, 120) AS OpTime, After_Value, Message, User_No
FROM dbo.BS_OperLog WHERE Module='attendance-person' AND Action='sync' ORDER BY ID_KEY DESC");
                return AttResult.Success(new
                {
                    hasSubSystem = flagRaw != null,
                    updateState1 = flagRaw == null ? (int?)null : Att.Int(flagRaw),
                    pendingSync = flagRaw == null || Att.Int(flagRaw) == 0,
                    lastSyncTime = last == null ? null : Att.Str(last["OpTime"]),
                    lastResult = last == null ? null : Att.Str(last["After_Value"]),
                    lastMessage = last == null ? null : Att.Str(last["Message"]),
                    lastOperator = last == null ? null : Att.Str(last["User_No"]),
                });
            }
        }

        public static AttResult Logs(int personId, string from, string to, int page, int pageSize)
        {
            using (var db = SqlAccess.Open())
            {
                var person = db.QuerySingleRow("SELECT Person_ID, Person_Name FROM dbo.ST_Person WHERE Person_ID=@id", SqlSession.P("@id", personId));
                if (person == null && db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Person WHERE Person_ID=@id", SqlSession.P("@id", personId)) == 0)
                    return AttResult.Fail(404, "40401", "人员考勤资料不存在");
                page = Math.Max(1, page);
                pageSize = Math.Max(1, Math.Min(200, pageSize <= 0 ? 20 : pageSize));
                DateTime fromDate, toDate;
                fromDate = DateTime.MinValue; toDate = DateTime.MaxValue;
                var hasFrom = !string.IsNullOrWhiteSpace(from) && Att.IsDate(from.Trim(), out fromDate);
                var hasTo = !string.IsNullOrWhiteSpace(to) && Att.IsDate(to.Trim(), out toDate);
                var where = " WHERE Person_ID=@id" + (hasFrom ? " AND Op_Time >= @from" : string.Empty) + (hasTo ? " AND Op_Time < @toEx" : string.Empty);
                var countParams = new Dictionary<string, object> { { "@id", personId } };
                if (hasFrom) countParams["@from"] = fromDate;
                if (hasTo) countParams["@toEx"] = toDate.AddDays(1);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_KqPersonLog" + where, countParams);
                var listParams = new Dictionary<string, object>(countParams);
                listParams["@s"] = (page - 1) * pageSize + 1;
                listParams["@e"] = page * pageSize;
                var rows = db.QueryRows(@"
SELECT ID_KEY, Person_ID, Change_Type, Field_List, Old_Value, New_Value, Operator, Op_Time, Remark
  FROM (SELECT l.*, ROW_NUMBER() OVER (ORDER BY ID_KEY DESC) AS rn FROM dbo.BS_KqPersonLog l" + where + @") t
 WHERE t.rn BETWEEN @s AND @e ORDER BY ID_KEY DESC", listParams);
                var name = person == null ? null : Att.Str(person["Person_Name"]);
                var items = rows.Select(r =>
                {
                    var ct = Att.Int(r["Change_Type"]);
                    return new
                    {
                        idKey = Convert.ToInt64(r["ID_KEY"], CultureInfo.InvariantCulture),
                        personId = Att.Int(r["Person_ID"]),
                        personName = name,
                        changeType = ct,
                        changeTypeText = ct == 1 ? "单人编辑" : ct == 2 ? "批量修改" : ct == 3 ? "同步" : ct == 4 ? "排班写入" : "变更",
                        fieldList = Att.Str(r["Field_List"]),
                        oldValue = r["Old_Value"] == null ? null : Att.Str(r["Old_Value"]),
                        newValue = r["New_Value"] == null ? null : Att.Str(r["New_Value"]),
                        @operator = r["Operator"] == null ? null : Att.Str(r["Operator"]),
                        opTime = r["Op_Time"] == null ? null : Convert.ToDateTime(r["Op_Time"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        remark = r["Remark"] == null ? null : Att.Str(r["Remark"]),
                    };
                }).ToList();
                return AttResult.Success(new { items = items, total = total, page = page, pageSize = pageSize });
            }
        }
    }
}

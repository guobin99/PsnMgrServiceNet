using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>班次设置：正常(A)/规律(B)/灵活(C)/自定义(D) 四类班次及子项；编号统一调用 CS 存储过程 KQ_pd_GetMaxClassNo。</summary>
    public static class AttendanceShifts
    {
        private const string LockClassNo = "KQ.Class.No";

        private class BaseRow
        {
            public string ClassNo { get; set; }
            public string ClassName { get; set; }
            public string ClassType { get; set; }
            public int? ClassMark { get; set; }
            public string Remark { get; set; }
            public string StartDate { get; set; }
            public int? RuleMode { get; set; }
            public int? RuleCycle { get; set; }
            public DateTime? UpdateDate { get; set; }
            public string UserNo { get; set; }
        }

        private class SubRow
        {
            public int IdKey { get; set; }
            public string ClassNo { get; set; }
            public string ShiftClassNo { get; set; }
            public int? ShiftDays { get; set; }
            public string WorktimeDate { get; set; }
            public string DayClassNo { get; set; }
            public string OfWeek { get; set; }
            public string ClassName { get; set; }
            public int SortNo { get; set; }
        }

        private class SectionVal
        {
            public int Index { get; set; }
            public bool Used { get; set; }
            public string InTime { get; set; }
            public string OutTime { get; set; }
            public int Ahead { get; set; }
            public int After { get; set; }
            public int Deduct { get; set; }
            public int InCard { get; set; }
            public int OutCard { get; set; }
            public bool Overtime { get; set; }
        }

        private static string TypeName(string type)
        {
            return type == "A" ? "正常班次" : type == "B" ? "规律班次" : type == "C" ? "灵活班次" : type == "D" ? "自定义班次" : "未知类型";
        }

        private static string[] NormalSections()
        {
            return new[] { "A", "B", "C", "D" };
        }

        private static string DateText(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
        }

        /* ==================== 读取 ==================== */

        private static BaseRow LoadBase(SqlSession db, string classNo)
        {
            var no = (classNo ?? string.Empty).Trim().ToUpperInvariant();
            if (no.Length < 2) return null;
            var type = no.Substring(0, 1);
            if (type == "A")
            {
                var r = db.QuerySingleRow("SELECT Class_No, Class_Name, Class_Mark, Remark, User_No, Update_Date FROM dbo.KQ_Class WHERE Class_No=@no", SqlSession.P("@no", no));
                if (r == null) return null;
                return new BaseRow
                {
                    ClassNo = Att.Str(r["Class_No"]), ClassName = Att.Str(r["Class_Name"]), ClassType = "A", ClassMark = Att.NInt(r["Class_Mark"]),
                    Remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), UserNo = r["User_No"] == null ? null : Att.Str(r["User_No"]),
                    UpdateDate = r["Update_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Update_Date"]),
                };
            }
            if (type == "B")
            {
                var r = db.QuerySingleRow("SELECT Class_No, Class_Name, Start_Date, Rule_Mode, Rule_Cycle, Remark, User_No, Update_Date FROM dbo.KQ_RuleClass WHERE Class_No=@no", SqlSession.P("@no", no));
                if (r == null) return null;
                return new BaseRow
                {
                    ClassNo = Att.Str(r["Class_No"]), ClassName = Att.Str(r["Class_Name"]), ClassType = "B",
                    StartDate = r["Start_Date"] == null ? null : Att.Str(r["Start_Date"]), RuleMode = Att.NInt(r["Rule_Mode"]), RuleCycle = Att.NInt(r["Rule_Cycle"]),
                    Remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), UserNo = r["User_No"] == null ? null : Att.Str(r["User_No"]),
                    UpdateDate = r["Update_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Update_Date"]),
                };
            }
            if (type == "C" || type == "D")
            {
                var table = type == "C" ? "KQ_AgileClass" : "KQ_DefineClass";
                var r = db.QuerySingleRow("SELECT Class_No, Class_Name, Remark, User_No, Update_Date FROM dbo." + table + " WHERE Class_No=@no", SqlSession.P("@no", no));
                if (r == null) return null;
                return new BaseRow
                {
                    ClassNo = Att.Str(r["Class_No"]), ClassName = Att.Str(r["Class_Name"]), ClassType = type,
                    Remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), UserNo = r["User_No"] == null ? null : Att.Str(r["User_No"]),
                    UpdateDate = r["Update_Date"] == null ? (DateTime?)null : Convert.ToDateTime(r["Update_Date"]),
                };
            }
            return null;
        }

        private static BaseRow LoadBaseAny(SqlSession db, string classNo)
        {
            var b = LoadBase(db, classNo);
            if (b != null) return b;
            // 编号首字母可能不是 A–D（现场脏数据）：从 V_KQClassInfo 找实际类型
            var t = db.Scalar("SELECT TOP 1 Class_Type FROM dbo.V_KQClassInfo WHERE Class_No=@no", SqlSession.P("@no", (classNo ?? string.Empty).Trim().ToUpperInvariant()));
            if (t == null) return null;
            return LoadBase(db, (classNo ?? string.Empty).Trim().ToUpperInvariant());
        }

        private static List<SubRow> LoadSubRows(SqlSession db, string type, string classNo)
        {
            if (type == "B")
            {
                return db.QueryRows(@"
SELECT s.ID_KEY, s.Class_No, s.Shift_ClassNo, s.Shift_Days, NULL AS Worktime_Date, NULL AS Day_ClassNo, NULL AS OfWeek, c.Class_Name, 0 AS SortNo
  FROM dbo.KQ_RuleClassSub s LEFT JOIN dbo.KQ_Class c ON c.Class_No=s.Shift_ClassNo
 WHERE s.Class_No=@no ORDER BY s.ID_KEY", SqlSession.P("@no", classNo)).Select(MapSub).ToList();
            }
            if (type == "C")
            {
                return db.QueryRows(@"
SELECT s.ID_KEY, s.Class_No, s.Shift_ClassNo, NULL AS Shift_Days, NULL AS Worktime_Date, NULL AS Day_ClassNo, NULL AS OfWeek, c.Class_Name, 0 AS SortNo
  FROM dbo.KQ_AgileClassSub s LEFT JOIN dbo.KQ_Class c ON c.Class_No=s.Shift_ClassNo
 WHERE s.Class_No=@no ORDER BY s.ID_KEY", SqlSession.P("@no", classNo)).Select(MapSub).ToList();
            }
            if (type == "D")
            {
                return db.QueryRows(@"
SELECT s.ID_KEY, s.Class_No, NULL AS Shift_ClassNo, NULL AS Shift_Days, s.Worktime_Date, s.Day_ClassNo, s.OfWeek, c.Class_Name, 0 AS SortNo
  FROM dbo.KQ_DefineClassSub s LEFT JOIN dbo.KQ_Class c ON c.Class_No=s.Day_ClassNo
 WHERE s.Class_No=@no ORDER BY s.Worktime_Date, s.ID_KEY", SqlSession.P("@no", classNo)).Select(MapSub).ToList();
            }
            return new List<SubRow>();
        }

        private static SubRow MapSub(Dictionary<string, object> r)
        {
            return new SubRow
            {
                IdKey = Att.Int(r["ID_KEY"]),
                ClassNo = Att.Str(r["Class_No"]),
                ShiftClassNo = r["Shift_ClassNo"] == null ? null : Att.Str(r["Shift_ClassNo"]),
                ShiftDays = Att.NInt(r["Shift_Days"]),
                WorktimeDate = r["Worktime_Date"] == null ? null : Att.Str(r["Worktime_Date"]),
                DayClassNo = r["Day_ClassNo"] == null ? null : Att.Str(r["Day_ClassNo"]),
                OfWeek = r["OfWeek"] == null ? null : Att.Str(r["OfWeek"]),
                ClassName = r["Class_Name"] == null ? null : Att.Str(r["Class_Name"]),
                SortNo = Att.Int(r["SortNo"]),
            };
        }

        private static object SubDto(string type, SubRow s, int seq)
        {
            if (type == "D")
            {
                DateTime d;
                Att.IsDate(s.WorktimeDate ?? string.Empty, out d);
                return new
                {
                    idKey = s.IdKey, worktimeDate = s.WorktimeDate, ofWeek = s.OfWeek,
                    weekday = d == DateTime.MinValue ? string.Empty : WeekdayText(d),
                    dayClassNo = s.DayClassNo, className = s.ClassName ?? string.Empty, classNo = s.DayClassNo ?? string.Empty,
                };
            }
            return new
            {
                idKey = s.IdKey, shiftClassNo = s.ShiftClassNo, classNo = s.ShiftClassNo, className = s.ClassName ?? string.Empty,
                shiftDays = type == "B" ? (s.ShiftDays ?? 0) : (int?)null, seq = seq,
            };
        }

        private static string WeekdayText(DateTime d)
        {
            var names = new[] { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
            return names[(int)d.DayOfWeek];
        }

        private static object Refs(SqlSession db, BaseRow b, bool lockRows)
        {
            var hint = lockRows ? " WITH (UPDLOCK, HOLDLOCK)" : string.Empty;
            var persons = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Person" + hint + " WHERE Class_No=@no", SqlSession.P("@no", b.ClassNo));
            var ruleSubs = 0; var agileSubs = 0; var defineSubs = 0;
            if (b.ClassType == "A")
            {
                ruleSubs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_RuleClassSub" + hint + " WHERE Shift_ClassNo=@no", SqlSession.P("@no", b.ClassNo));
                agileSubs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_AgileClassSub" + hint + " WHERE Shift_ClassNo=@no", SqlSession.P("@no", b.ClassNo));
                defineSubs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_DefineClassSub" + hint + " WHERE Day_ClassNo=@no", SqlSession.P("@no", b.ClassNo));
            }
            var total = persons + ruleSubs + agileSubs + defineSubs;
            return new
            {
                personCount = persons, ruleSubCount = ruleSubs, agileSubCount = agileSubs, defineSubCount = defineSubs, total = total, canDelete = total == 0,
            };
        }

        private static List<SectionVal> LoadSections(SqlSession db, string classNo, out List<string> warnings)
        {
            warnings = new List<string>();
            var r = db.QuerySingleRow("SELECT * FROM dbo.KQ_Class WHERE Class_No=@no", SqlSession.P("@no", classNo));
            var list = new List<SectionVal>();
            if (r == null) return list;
            for (var i = 1; i <= 5; i++)
            {
                var sec = new SectionVal
                {
                    Index = i,
                    InTime = r.ContainsKey("Sect" + i + "_InTime") && r["Sect" + i + "_InTime"] != null ? Att.Str(r["Sect" + i + "_InTime"]) : null,
                    OutTime = r.ContainsKey("Sect" + i + "_OutTime") && r["Sect" + i + "_OutTime"] != null ? Att.Str(r["Sect" + i + "_OutTime"]) : null,
                    Ahead = Att.Int(Get(r, "Sect" + i + "_Ahead"), 0), After = Att.Int(Get(r, "Sect" + i + "_After"), 0), Deduct = Att.Int(Get(r, "Sect" + i + "_Deduct"), 0),
                    InCard = Att.Int(Get(r, "Sect" + i + "_InCard"), 1), OutCard = Att.Int(Get(r, "Sect" + i + "_OutCard"), 1), Overtime = Att.Bool(Get(r, "Sect" + i + "_Overtime"), false),
                };
                sec.Used = !string.IsNullOrWhiteSpace(sec.InTime) || !string.IsNullOrWhiteSpace(sec.OutTime);
                list.Add(sec);
                int inMin, outMin; string tmp;
                if (sec.Used && Att.TryParseKqTime(sec.InTime, out inMin, out tmp) && Att.TryParseKqTime(sec.OutTime, out outMin, out tmp) && outMin > inMin)
                {
                    if (sec.Ahead + sec.After > outMin - inMin)
                        warnings.Add("第 " + i + " 段提前 " + sec.Ahead + " 分钟 + 推后 " + sec.After + " 分钟，超过段时长 " + (outMin - inMin) + " 分钟（仅提示，不阻断）");
                }
            }
            return list;
        }

        private static object Get(Dictionary<string, object> row, string key)
        {
            object value;
            if (row != null && row.TryGetValue(key, out value)) return value;
            return null;
        }

        private static object BuildDetail(SqlSession db, BaseRow b)
        {
            var subs = LoadSubRows(db, b.ClassType, b.ClassNo);
            var refs = Refs(db, b, false);
            List<object> sections = new List<object>();
            var warnings = new List<string>();
            if (b.ClassType == "A")
            {
                foreach (var s in LoadSections(db, b.ClassNo, out warnings))
                {
                    sections.Add(new
                    {
                        index = s.Index, used = s.Used, enabled = s.Used, inTime = s.InTime ?? string.Empty, outTime = s.OutTime ?? string.Empty,
                        ahead = s.Ahead, after = s.After, deduct = s.Deduct, inCard = s.InCard, outCard = s.OutCard, overtime = s.Overtime,
                    });
                }
            }
            var subList = new List<object>();
            for (var i = 0; i < subs.Count; i++) subList.Add(SubDto(b.ClassType, subs[i], i + 1));
            var cycleMismatch = false;
            if (b.ClassType == "B")
            {
                var sum = subs.Sum(s => s.ShiftDays ?? 0);
                if ((b.RuleCycle ?? 0) != sum) { cycleMismatch = true; warnings.Add("循环天数(" + (b.RuleCycle ?? 0) + ")与子项天数合计(" + sum + ")不一致，预览时将按实际子项合计执行"); }
            }
            return new
            {
                classNo = b.ClassNo, className = b.ClassName, classType = b.ClassType, typeName = TypeName(b.ClassType),
                classMark = b.ClassMark, remark = b.Remark ?? string.Empty, startDate = b.StartDate ?? string.Empty,
                ruleMode = b.RuleMode ?? 0, ruleCycle = b.RuleCycle ?? 0, updateDate = DateText(b.UpdateDate), userNo = b.UserNo ?? string.Empty,
                sections = sections, subs = subList, subCount = subs.Count, subDaysSum = subs.Sum(s => s.ShiftDays ?? 0),
                refs = refs, warnings = warnings, cycleMismatch = cycleMismatch,
                isSaturdayOrSunday = ParamValue(db, "Is_SaturdayOrSunday"),
            };
        }

        private static bool ParamValue(SqlSession db, string code)
        {
            var raw = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code=@c ORDER BY Param_ID DESC", SqlSession.P("@c", code));
            return raw != null && Att.Bool(raw, false);
        }

        public static AttResult List(string type, string keyword)
        {
            using (var db = SqlAccess.Open())
            {
                var items = new List<object>();
                var counts = new Dictionary<string, int> { { "A", 0 }, { "B", 0 }, { "C", 0 }, { "D", 0 } };
                var typeFilter = (type ?? string.Empty).Trim().ToUpperInvariant();
                if (typeFilter.Length > 0 && !NormalSections().Contains(typeFilter))
                    return AttResult.Fail(400, "40001", "type 仅允许 A/B/C/D");

                var rows = db.QueryRows(@"
SELECT Class_No, Class_Name, Class_Mark, Remark, Update_Date,
       (SELECT COUNT(1) FROM dbo.KQ_Person p WHERE p.Class_No=c.Class_No) AS PersonRefs,
       (SELECT COUNT(1) FROM dbo.KQ_RuleClassSub r WHERE r.Shift_ClassNo=c.Class_No) AS RuleRefs,
       (SELECT COUNT(1) FROM dbo.KQ_AgileClassSub a WHERE a.Shift_ClassNo=c.Class_No) AS AgileRefs,
       (SELECT COUNT(1) FROM dbo.KQ_DefineClassSub d WHERE d.Day_ClassNo=c.Class_No) AS DefineRefs,
       (CASE WHEN Sect1_InTime IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN Sect2_InTime IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN Sect3_InTime IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN Sect4_InTime IS NOT NULL THEN 1 ELSE 0 END + CASE WHEN Sect5_InTime IS NOT NULL THEN 1 ELSE 0 END) AS SectCount
  FROM dbo.KQ_Class c ORDER BY Class_No").Select(r => new
                {
                    classNo = Att.Str(r["Class_No"]), className = Att.Str(r["Class_Name"]), classType = "A", typeName = TypeName("A"),
                    classMark = Att.NInt(r["Class_Mark"]), remark = r["Remark"] == null ? null : Att.Str(r["Remark"]),
                    subCount = Att.Int(r["SectCount"]), subDaysSum = (int?)null, startDate = (string)null, ruleCycle = (int?)null,
                    personRefCount = Att.Int(r["PersonRefs"]), otherRefCount = Att.Int(r["RuleRefs"]) + Att.Int(r["AgileRefs"]) + Att.Int(r["DefineRefs"]),
                    refCount = Att.Int(r["PersonRefs"]) + Att.Int(r["RuleRefs"]) + Att.Int(r["AgileRefs"]) + Att.Int(r["DefineRefs"]),
                    updateDate = r["Update_Date"] == null ? null : Convert.ToDateTime(r["Update_Date"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                }).Cast<object>().ToList();
                counts["A"] = rows.Count;

                var ruleRows = db.QueryRows(@"
SELECT c.Class_No, c.Class_Name, c.Start_Date, c.Rule_Mode, c.Rule_Cycle, c.Remark, c.Update_Date,
       (SELECT COUNT(1) FROM dbo.KQ_RuleClassSub s WHERE s.Class_No=c.Class_No) AS SubCount,
       (SELECT ISNULL(SUM(s.Shift_Days),0) FROM dbo.KQ_RuleClassSub s WHERE s.Class_No=c.Class_No) AS DaysSum,
       (SELECT COUNT(1) FROM dbo.KQ_Person p WHERE p.Class_No=c.Class_No) AS PersonRefs
  FROM dbo.KQ_RuleClass c ORDER BY c.Class_No").Select(r =>
                {
                    var refs = Att.Int(r["PersonRefs"]);
                    return (object)new
                    {
                        classNo = Att.Str(r["Class_No"]), className = Att.Str(r["Class_Name"]), classType = "B", typeName = TypeName("B"),
                        classMark = (int?)null, remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), subCount = Att.Int(r["SubCount"]),
                        subDaysSum = Att.Int(r["DaysSum"]), startDate = r["Start_Date"] == null ? null : Att.Str(r["Start_Date"]),
                        ruleCycle = Att.NInt(r["Rule_Cycle"]), personRefCount = refs, otherRefCount = 0, refCount = refs,
                        updateDate = r["Update_Date"] == null ? null : Convert.ToDateTime(r["Update_Date"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    };
                }).ToList();
                counts["B"] = ruleRows.Count;

                var agileRows = db.QueryRows(@"
SELECT c.Class_No, c.Class_Name, c.Remark, c.Update_Date,
       (SELECT COUNT(1) FROM dbo.KQ_AgileClassSub s WHERE s.Class_No=c.Class_No) AS SubCount,
       (SELECT COUNT(1) FROM dbo.KQ_Person p WHERE p.Class_No=c.Class_No) AS PersonRefs
  FROM dbo.KQ_AgileClass c ORDER BY c.Class_No").Select(r =>
                {
                    var refs = Att.Int(r["PersonRefs"]);
                    return (object)new
                    {
                        classNo = Att.Str(r["Class_No"]), className = Att.Str(r["Class_Name"]), classType = "C", typeName = TypeName("C"),
                        classMark = (int?)null, remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), subCount = Att.Int(r["SubCount"]),
                        subDaysSum = (int?)null, startDate = (string)null, ruleCycle = (int?)null, personRefCount = refs, otherRefCount = 0, refCount = refs,
                        updateDate = r["Update_Date"] == null ? null : Convert.ToDateTime(r["Update_Date"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    };
                }).ToList();
                counts["C"] = agileRows.Count;

                var defineRows = db.QueryRows(@"
SELECT c.Class_No, c.Class_Name, c.Remark, c.Update_Date,
       (SELECT COUNT(1) FROM dbo.KQ_DefineClassSub s WHERE s.Class_No=c.Class_No) AS SubCount,
       (SELECT COUNT(1) FROM dbo.KQ_Person p WHERE p.Class_No=c.Class_No) AS PersonRefs
  FROM dbo.KQ_DefineClass c ORDER BY c.Class_No").Select(r =>
                {
                    var refs = Att.Int(r["PersonRefs"]);
                    return (object)new
                    {
                        classNo = Att.Str(r["Class_No"]), className = Att.Str(r["Class_Name"]), classType = "D", typeName = TypeName("D"),
                        classMark = (int?)null, remark = r["Remark"] == null ? null : Att.Str(r["Remark"]), subCount = Att.Int(r["SubCount"]),
                        subDaysSum = (int?)null, startDate = (string?)null, ruleCycle = (int?)null, personRefCount = refs, otherRefCount = 0, refCount = refs,
                        updateDate = r["Update_Date"] == null ? null : Convert.ToDateTime(r["Update_Date"]).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    };
                }).ToList();
                counts["D"] = defineRows.Count;

                var all = rows.Concat(ruleRows).Concat(agileRows).Concat(defineRows).ToList();
                if (typeFilter.Length > 0) all = all.Where(x => (string)x.GetType().GetProperty("classType").GetValue(x, null) == typeFilter).ToList();
                var kw = (keyword ?? string.Empty).Trim();
                if (kw.Length > 0)
                    all = all.Where(x => ((string)x.GetType().GetProperty("classNo").GetValue(x, null) ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        || ((string)x.GetType().GetProperty("className").GetValue(x, null) ?? string.Empty).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                return AttResult.Success(new { items = all, total = all.Count, counts = counts });
            }
        }

        public static AttResult Detail(string classNo)
        {
            using (var db = SqlAccess.Open())
            {
                var b = LoadBaseAny(db, classNo);
                if (b == null) return AttResult.Fail(404, "40401", "班次[" + (classNo ?? string.Empty).Trim() + "]不存在或已被删除");
                return AttResult.Success(BuildDetail(db, b));
            }
        }

        /* ==================== 校验 ==================== */

        private static bool NormalClassExists(SqlSession db, string classNo)
        {
            return db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Class WHERE Class_No=@no", SqlSession.P("@no", classNo)) > 0;
        }

        private static void NormalizeClassName(SqlSession db, string type, string raw, string excludeClassNo, out string name, out string error)
        {
            name = (raw ?? string.Empty).Trim(); error = null;
            if (name.Length == 0) { error = "班次名称不能为空"; return; }
            if (Att.DbLen(name) > 40) { error = "班次名称过长：最多 40 字节（约 20 个汉字）"; return; }
            var table = type == "A" ? "KQ_Class" : type == "B" ? "KQ_RuleClass" : type == "C" ? "KQ_AgileClass" : "KQ_DefineClass";
            var dup = db.ScalarInt("SELECT COUNT(1) FROM dbo." + table + " WHERE Class_Name=@n AND Class_No<>@no", SqlSession.P("@n", name), SqlSession.P("@no", excludeClassNo ?? string.Empty));
            if (dup > 0) error = "班次名称“" + name + "”已存在，请更换名称";
        }

        private static void ValidateSections(List<AttShiftSection> input, out List<SectionVal> result, out List<string> warnings, out string error)
        {
            warnings = new List<string>();
            result = new List<SectionVal>();
            error = null;
            var arr = new SectionVal[6];
            for (var i = 1; i <= 5; i++)
            {
                arr[i] = new SectionVal { Index = i, Used = false, InTime = null, OutTime = null, Ahead = 0, After = 0, Deduct = 0, InCard = 1, OutCard = 1, Overtime = false };
            }
            if (input != null)
            {
                var seq = 0;
                foreach (var raw in input)
                {
                    seq++;
                    if (raw == null) continue;
                    var idx = raw.Index.HasValue && raw.Index.Value >= 1 && raw.Index.Value <= 5 ? raw.Index.Value : seq;
                    if (idx < 1 || idx > 5 || arr[idx] == null) { error = "段次序号必须在 1–5 之间"; return; }
                    var s = arr[idx];
                    var inRaw = (raw.InTime ?? string.Empty).Trim();
                    var outRaw = (raw.OutTime ?? string.Empty).Trim();
                    if (inRaw.Length == 0 && outRaw.Length == 0) { s.Used = false; continue; }
                    if (inRaw.Length == 0 || outRaw.Length == 0)
                    {
                        error = "第 " + idx + " 段次不完整：上下班时间必须同时填写或同时留空";
                        return;
                    }
                    int inMin, outMin; string inNorm, outNorm;
                    if (!Att.TryParseKqTime(inRaw, out inMin, out inNorm)) { error = "第 " + idx + " 段上班时间格式非法（应为 HH:MM，允许 24:00–47:59 表示次日）"; return; }
                    if (!Att.TryParseKqTime(outRaw, out outMin, out outNorm)) { error = "第 " + idx + " 段下班时间格式非法（应为 HH:MM，允许 24:00–47:59 表示次日）"; return; }
                    if (outMin <= inMin) { error = "第 " + idx + " 段下班时间必须晚于上班时间（跨天请使用 24:00–47:59）"; return; }
                    s.Used = true; s.InTime = inNorm; s.OutTime = outNorm;
                    s.Ahead = raw.Ahead ?? 0; s.After = raw.After ?? 0; s.Deduct = raw.Deduct ?? 0;
                    s.InCard = raw.InCard ?? 1; s.OutCard = raw.OutCard ?? 1; s.Overtime = raw.Overtime ?? false;
                    if (s.Ahead < 0 || s.Ahead > 1440 || s.After < 0 || s.After > 1440 || s.Deduct < 0 || s.Deduct > 1440)
                    { error = "第 " + idx + " 段提前/推后/扣除分钟数必须在 0–1440 之间"; return; }
                    if ((s.InCard != 0 && s.InCard != 1 && s.InCard != 2) || (s.OutCard != 0 && s.OutCard != 1 && s.OutCard != 2))
                    { error = "第 " + idx + " 段上下班刷卡只能为 0(否)/1(是)/2(可)"; return; }
                    if (s.Ahead + s.After > outMin - inMin)
                        warnings.Add("第 " + idx + " 段提前 " + s.Ahead + " 分钟 + 推后 " + s.After + " 分钟，超过段时长 " + (outMin - inMin) + " 分钟（仅提示，不阻断）");
                }
            }
            var highest = 0;
            for (var i = 1; i <= 5; i++) if (arr[i].Used) highest = i;
            for (var i = 1; i <= highest; i++)
            {
                if (!arr[i].Used)
                {
                    error = "段次必须从第 1 段开始连续填写，不能跳过第 " + i + " 段（第 " + i + " 段不完整时不能设置后续段）";
                    return;
                }
            }
            for (var i = 1; i <= 5; i++) result.Add(arr[i]);
        }

        private static void WriteSections(SqlSession db, string classNo, List<SectionVal> sections, bool insert)
        {
            var cols = new List<string>();
            var vals = new List<string>();
            var ps = new Dictionary<string, object>();
            foreach (var s in sections)
            {
                cols.Add("Sect" + s.Index + "_Ahead"); ps["@A" + s.Index] = s.Used ? s.Ahead : 0; vals.Add("@A" + s.Index);
                cols.Add("Sect" + s.Index + "_InTime"); ps["@I" + s.Index] = s.Used ? (object)s.InTime : DBNull.Value; vals.Add("@I" + s.Index);
                cols.Add("Sect" + s.Index + "_InCard"); ps["@IC" + s.Index] = s.Used ? s.InCard : 1; vals.Add("@IC" + s.Index);
                cols.Add("Sect" + s.Index + "_OutTime"); ps["@O" + s.Index] = s.Used ? (object)s.OutTime : DBNull.Value; vals.Add("@O" + s.Index);
                cols.Add("Sect" + s.Index + "_OutCard"); ps["@OC" + s.Index] = s.Used ? s.OutCard : 1; vals.Add("@OC" + s.Index);
                cols.Add("Sect" + s.Index + "_After"); ps["@AF" + s.Index] = s.Used ? s.After : 0; vals.Add("@AF" + s.Index);
                cols.Add("Sect" + s.Index + "_Deduct"); ps["@D" + s.Index] = s.Used ? s.Deduct : 0; vals.Add("@D" + s.Index);
                cols.Add("Sect" + s.Index + "_Overtime"); ps["@OT" + s.Index] = s.Used && s.Overtime ? 1 : 0; vals.Add("@OT" + s.Index);
            }
            if (insert)
            {
                ps["@no"] = classNo;
                db.Exec("INSERT INTO dbo.KQ_Class(Class_No, Class_Name, Class_Mark, Remark, User_No, Update_Date, " + string.Join(", ", cols) + ") VALUES (@no, '', 1, NULL, NULL, GETDATE(), " + string.Join(", ", vals) + ")", ps);
            }
            else
            {
                ps["@no"] = classNo;
                var sets = new List<string>();
                for (var i = 0; i < cols.Count; i++) sets.Add(cols[i] + "=" + vals[i]);
                db.Exec("UPDATE dbo.KQ_Class SET " + string.Join(", ", sets) + " WHERE Class_No=@no", ps);
            }
        }

        private class NormalizedSubs
        {
            public List<AttShiftSub> Items { get; set; }
            public int DaysSum { get; set; }
        }

        /// <summary>组合班次子项校验：只允许引用 KQ_Class；B 天数合计≤31 段/31 天以内；C 不得重复；D 同日唯一。</summary>
        private static AttResult ValidateSubs(SqlSession db, string type, List<AttShiftSub> input, bool requireAtLeastOne, out List<AttShiftSub> normalized, out int daysSum)
        {
            normalized = new List<AttShiftSub>(); daysSum = 0;
            var list = input ?? new List<AttShiftSub>();
            if (requireAtLeastOne && list.Count == 0) return AttResult.Fail(409, Att.CodeShift, "子项至少需要 1 条");
            if ((type == "B" || type == "C") && list.Count > 31) return AttResult.Fail(409, Att.CodeShift, "子项最多 31 条（当前 " + list.Count + " 条）");
            if (type == "D" && list.Count > 3660) return AttResult.Fail(409, Att.CodeShift, "日历明细最多 3660 条");
            var seenClass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in list)
            {
                if (raw == null) continue;
                if (type == "B" || type == "C")
                {
                    var cno = (raw.ShiftClassNo ?? raw.ClassNo ?? string.Empty).Trim().ToUpperInvariant();
                    if (cno.Length == 0) return AttResult.Fail(409, Att.CodeShift, "子项的小班次编号不能为空");
                    if (!NormalClassExists(db, cno)) return AttResult.Fail(409, Att.CodeShift, "子项班次[" + cno + "]不存在或不是正常班次（组合班次只能引用正常班次）");
                    if (type == "C" && !seenClass.Add(cno)) return AttResult.Fail(409, Att.CodeShift, "灵活班次子项不得重复：小班次[" + cno + "]出现多次");
                    var days = 0;
                    if (type == "B")
                    {
                        days = raw.ShiftDays ?? raw.Days ?? 0;
                        if (days < 1 || days > 31) return AttResult.Fail(409, Att.CodeShift, "规律班次子项天数必须在 1–31 之间（小班次 " + cno + "）");
                        daysSum += days;
                    }
                    normalized.Add(new AttShiftSub { IdKey = raw.IdKey, ShiftClassNo = cno, ShiftDays = type == "B" ? (int?)days : null });
                }
                else if (type == "D")
                {
                    var dateText = (raw.WorktimeDate ?? string.Empty).Trim();
                    DateTime d;
                    if (!Att.IsDate(dateText, out d)) return AttResult.Fail(409, Att.CodeShift, "日历明细日期非法：" + dateText);
                    if (!seenDate.Add(dateText)) return AttResult.Fail(409, Att.CodeShift, "自定义班次同一天只能有一条记录：" + dateText);
                    var cno = (raw.DayClassNo ?? raw.ClassNo ?? string.Empty).Trim().ToUpperInvariant();
                    if (cno.Length == 0) return AttResult.Fail(409, Att.CodeShift, "日历明细 " + dateText + " 的小班次不能为空");
                    if (!NormalClassExists(db, cno)) return AttResult.Fail(409, Att.CodeShift, "日历明细 " + dateText + " 的班次[" + cno + "]不存在或不是正常班次");
                    normalized.Add(new AttShiftSub { IdKey = raw.IdKey, WorktimeDate = dateText, DayClassNo = cno });
                }
            }
            if (type == "B")
            {
                if (normalized.Count > 31) return AttResult.Fail(409, Att.CodeShift, "规律班次子项最多 31 条");
                if (daysSum < 1) return AttResult.Fail(409, Att.CodeShift, "规律班次子项天数合计必须大于 0");
            }
            return null;
        }

        /* ==================== 新增 / 修改 ==================== */

        public static AttResult Create(AttShiftSaveRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var type = (req.ClassType ?? string.Empty).Trim().ToUpperInvariant();
                if (!NormalSections().Contains(type)) return AttResult.Fail(400, "40001", "班次类型 ClassType 仅允许 A（正常）/B（规律）/C（灵活）/D（自定义）");
                if (type != "A" && db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Class") == 0)
                    return AttResult.Fail(409, Att.CodeShift, "还没有正常班次，请先创建至少一个正常班次（A 类），再创建组合班次");

                string name, nameErr;
                NormalizeClassName(db, type, req.ClassName, null, out name, out nameErr);
                if (nameErr != null) return AttResult.Fail(409, Att.CodeShift, nameErr);
                var remark = Att.Trim(req.Remark);
                if (Att.DbLen(remark) > 100) return AttResult.Fail(400, "40001", "备注不能超过 100 字节");

                List<SectionVal> sections = null; List<string> warnings = new List<string>();
                List<AttShiftSub> subs = null; var daysSum = 0;
                if (type == "A")
                {
                    string secErr;
                    ValidateSections(req.Sections, out sections, out warnings, out secErr);
                    if (secErr != null) return AttResult.Fail(409, Att.CodeShift, secErr);
                }
                else if (type == "B")
                {
                    DateTime sd;
                    if (!Att.IsDate(Att.Trim(req.StartDate), out sd)) return AttResult.Fail(400, "40001", "规律班次起始日期必填，格式 yyyy-MM-dd");
                    var rm = req.RuleMode ?? 0;
                    if (rm < 0 || rm > 2) return AttResult.Fail(400, "40001", "轮班模式只能为 0(按天数轮班)/1(按月数轮班)/2(在月内轮班)");
                    var inv = ValidateSubs(db, type, req.Subs, true, out subs, out daysSum);
                    if (inv != null) return inv;
                    if (req.RuleCycle.HasValue && req.RuleCycle.Value != daysSum)
                        return AttResult.Fail(409, Att.CodeShift, "规律班次循环天数(" + req.RuleCycle.Value + ")与子项天数合计(" + daysSum + ")不一致");
                }
                else if (type == "C" || type == "D")
                {
                    var inv = ValidateSubs(db, type, req.Subs ?? new List<AttShiftSub>(), type == "C", out subs, out daysSum);
                    if (inv != null) return inv;
                }

                if (!Att.TryAppLock(db, LockClassNo, 5000))
                    return AttResult.Fail(409, Att.CodeShift, "班次编号正在被其他操作占用，请稍后重试");
                string classNo = null;
                try
                {
                    db.Begin();
                    try
                    {
                        var rawNo = db.Scalar("EXEC dbo.KQ_pd_GetMaxClassNo @ClassType", SqlSession.P("@ClassType", type));
                        classNo = rawNo == null ? string.Empty : Att.Str(rawNo).Trim().ToUpperInvariant();
                        if (classNo.Length != 6 || classNo.Substring(0, 1) != type)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeShiftNoLimit, "班次编号生成失败（KQ_pd_GetMaxClassNo 返回：" + classNo + "）");
                        }
                        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.V_KQClassInfo WHERE Class_No=@no", SqlSession.P("@no", classNo)) > 0)
                        {
                            db.Rollback();
                            return AttResult.Fail(409, Att.CodeShift, "生成的班次编号 " + classNo + " 已存在，请重试");
                        }
                        if (type == "A")
                        {
                            var mark = req.ClassMark ?? 1;
                            if (mark < 1 || mark > 12) { db.Rollback(); return AttResult.Fail(400, "40001", "班次记号必须为 1–12 的整数（对应 CS 下拉 A–L）"); }
                            db.Exec("INSERT INTO dbo.KQ_Class(Class_No, Class_Name, Class_Mark, Remark, User_No, Update_Date) VALUES (@no, @n, @m, @r, @u, GETDATE())",
                                SqlSession.P("@no", classNo), SqlSession.P("@n", name), SqlSession.P("@m", mark), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            WriteSections(db, classNo, sections, false);
                        }
                        else if (type == "B")
                        {
                            db.Exec("INSERT INTO dbo.KQ_RuleClass(Class_No, Class_Name, Start_Date, Rule_Mode, Rule_Cycle, Remark, User_No, Update_Date) VALUES (@no, @n, @sd, @rm, @rc, @r, @u, GETDATE())",
                                SqlSession.P("@no", classNo), SqlSession.P("@n", name), SqlSession.P("@sd", Att.Trim(req.StartDate)), SqlSession.P("@rm", req.RuleMode ?? 0),
                                SqlSession.P("@rc", daysSum), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            foreach (var s in subs) db.Exec("INSERT INTO dbo.KQ_RuleClassSub(Class_No, Shift_ClassNo, Shift_Days) VALUES (@no, @c, @d)", SqlSession.P("@no", classNo), SqlSession.P("@c", s.ShiftClassNo), SqlSession.P("@d", s.ShiftDays ?? 0));
                        }
                        else if (type == "C")
                        {
                            db.Exec("INSERT INTO dbo.KQ_AgileClass(Class_No, Class_Name, Remark, User_No, Update_Date) VALUES (@no, @n, @r, @u, GETDATE())",
                                SqlSession.P("@no", classNo), SqlSession.P("@n", name), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            foreach (var s in subs) db.Exec("INSERT INTO dbo.KQ_AgileClassSub(Class_No, Shift_ClassNo) VALUES (@no, @c)", SqlSession.P("@no", classNo), SqlSession.P("@c", s.ShiftClassNo));
                        }
                        else
                        {
                            db.Exec("INSERT INTO dbo.KQ_DefineClass(Class_No, Class_Name, Remark, User_No, Update_Date) VALUES (@no, @n, @r, @u, GETDATE())",
                                SqlSession.P("@no", classNo), SqlSession.P("@n", name), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)));
                            foreach (var s in subs)
                            {
                                DateTime d; Att.IsDate(s.WorktimeDate, out d);
                                db.Exec("INSERT INTO dbo.KQ_DefineClassSub(Class_No, Worktime_Date, OfWeek, Day_ClassNo) VALUES (@no, @d, @w, @c)",
                                    SqlSession.P("@no", classNo), SqlSession.P("@d", s.WorktimeDate), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", s.DayClassNo));
                            }
                        }
                        Att.Audit(db, userNo, "shift", "create", "KQ_" + (type == "A" ? "Class" : type == "B" ? "RuleClass" : type == "C" ? "AgileClass" : "DefineClass"), classNo,
                            null, name + " type=" + type + " subCount=" + ((subs ?? new List<AttShiftSub>()).Count), "新增" + TypeName(type));
                        db.Commit();
                    }
                    catch (Exception ex)
                    {
                        db.Rollback();
                        if (ex.Message.IndexOf("Over Max", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("99999", StringComparison.OrdinalIgnoreCase) >= 0)
                            return AttResult.Fail(409, Att.CodeShiftNoLimit, "同类班次编号已达上限 99999，无法新增");
                        if (ex.Message.IndexOf("PRIMARY", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("UNIQUE", StringComparison.OrdinalIgnoreCase) >= 0)
                            return AttResult.Fail(409, Att.CodeShiftNoLimit, "班次编号冲突，请重试");
                        throw;
                    }
                }
                finally
                {
                    Att.ReleaseAppLock(db, LockClassNo);
                }
                var created = LoadBase(db, classNo);
                return AttResult.Success(BuildDetail(db, created), warnings.Count > 0 ? string.Join("；", warnings) : null, TypeName(type) + "已新增，编号 " + classNo);
            }
        }

        public static AttResult Update(string classNo, AttShiftSaveRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, classNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次[" + classNo + "]不存在或已被删除");
                var type = current.ClassType;
                var name = req.ClassName == null ? current.ClassName : Att.Trim(req.ClassName);
                string nameErr;
                NormalizeClassName(db, type, name, current.ClassNo, out name, out nameErr);
                if (nameErr != null) return AttResult.Fail(409, Att.CodeShift, nameErr);
                var remark = req.Remark == null ? (current.Remark ?? string.Empty) : Att.Trim(req.Remark);
                if (Att.DbLen(remark) > 100) return AttResult.Fail(400, "40001", "备注不能超过 100 字节");

                List<SectionVal> sections = null; var warnings = new List<string>();
                List<AttShiftSub> subs = null; var daysSum = 0;
                if (type == "A")
                {
                    if (req.Sections != null)
                    {
                        string secErr;
                        ValidateSections(req.Sections, out sections, out warnings, out secErr);
                        if (secErr != null) return AttResult.Fail(409, Att.CodeShift, secErr);
                    }
                }
                else if (type == "B")
                {
                    var startDate = req.StartDate == null ? (current.StartDate ?? string.Empty) : req.StartDate.Trim();
                    DateTime sd;
                    if (!Att.IsDate(startDate, out sd)) return AttResult.Fail(400, "40001", "规律班次起始日期必填，格式 yyyy-MM-dd");
                    var rm = req.RuleMode ?? current.RuleMode ?? 0;
                    if (rm < 0 || rm > 2) return AttResult.Fail(400, "40001", "轮班模式只能为 0(按天数轮班)/1(按月数轮班)/2(在月内轮班)");
                    if (req.Subs != null)
                    {
                        var inv = ValidateSubs(db, type, req.Subs, true, out subs, out daysSum);
                        if (inv != null) return inv;
                    }
                    else
                    {
                        var existing = LoadSubRows(db, type, current.ClassNo).Select(r => new AttShiftSub { IdKey = r.IdKey, ShiftClassNo = r.ShiftClassNo, ShiftDays = r.ShiftDays }).ToList();
                        daysSum = existing.Sum(x => x.ShiftDays ?? 0);
                    }
                    if (req.RuleCycle.HasValue && req.RuleCycle.Value != daysSum)
                        return AttResult.Fail(409, Att.CodeShift, "规律班次循环天数(" + req.RuleCycle.Value + ")与子项天数合计(" + daysSum + ")不一致");
                }
                else
                {
                    if (req.Subs != null)
                    {
                        var inv = ValidateSubs(db, type, req.Subs, type == "C", out subs, out daysSum);
                        if (inv != null) return inv;
                    }
                }

                // 差量保存前确认所有 IdKey 属于当前班次
                if (subs != null && (type == "B" || type == "C" || type == "D"))
                {
                    var existingIds = new HashSet<int>(LoadSubRows(db, type, current.ClassNo).Select(s => s.IdKey));
                    var invalid = subs.FirstOrDefault(s => s.IdKey.HasValue && s.IdKey.Value > 0 && !existingIds.Contains(s.IdKey.Value));
                    if (invalid != null) return AttResult.Fail(409, Att.CodeShift, "子项 ID_KEY=" + invalid.IdKey + " 不属于班次 " + current.ClassNo + "，不能修改");
                    if (subs.Count(s => s.IdKey.HasValue && s.IdKey.Value > 0) != subs.Where(s => s.IdKey.HasValue && s.IdKey.Value > 0).Select(s => s.IdKey.Value).Distinct().Count())
                        return AttResult.Fail(409, Att.CodeShift, "同一子项 ID_KEY 在提交中出现多次");
                }

                db.Begin();
                try
                {
                    if (type == "A")
                    {
                        var mark = req.ClassMark ?? current.ClassMark ?? 1;
                        if (mark < 1 || mark > 12) { db.Rollback(); return AttResult.Fail(400, "40001", "班次记号必须为 1–12 的整数（对应 CS 下拉 A–L）"); }
                        var affected = db.Exec("UPDATE dbo.KQ_Class SET Class_Name=@n, Class_Mark=@m, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no",
                            SqlSession.P("@n", name), SqlSession.P("@m", mark), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                        if (affected != 1) throw new InvalidOperationException("班次记录已变化，保存失败");
                        if (sections != null) WriteSections(db, current.ClassNo, sections, false);
                    }
                    else if (type == "B")
                    {
                        var startDate = req.StartDate == null ? (current.StartDate ?? string.Empty) : req.StartDate.Trim();
                        var affected = db.Exec("UPDATE dbo.KQ_RuleClass SET Class_Name=@n, Start_Date=@sd, Rule_Mode=@rm, Rule_Cycle=@rc, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no",
                            SqlSession.P("@n", name), SqlSession.P("@sd", startDate), SqlSession.P("@rm", req.RuleMode ?? current.RuleMode ?? 0), SqlSession.P("@rc", daysSum),
                            SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                        if (affected != 1) throw new InvalidOperationException("班次记录已变化，保存失败");
                        if (subs != null) ApplySubDiff(db, "B", current.ClassNo, subs);
                    }
                    else if (type == "C")
                    {
                        var affected = db.Exec("UPDATE dbo.KQ_AgileClass SET Class_Name=@n, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no",
                            SqlSession.P("@n", name), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                        if (affected != 1) throw new InvalidOperationException("班次记录已变化，保存失败");
                        if (subs != null) ApplySubDiff(db, "C", current.ClassNo, subs);
                    }
                    else
                    {
                        var affected = db.Exec("UPDATE dbo.KQ_DefineClass SET Class_Name=@n, Remark=@r, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no",
                            SqlSession.P("@n", name), SqlSession.P("@r", remark.Length == 0 ? (object)DBNull.Value : remark), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                        if (affected != 1) throw new InvalidOperationException("班次记录已变化，保存失败");
                        if (subs != null) ApplySubDiff(db, "D", current.ClassNo, subs);
                    }
                    Att.Audit(db, userNo, "shift", "update", "KQ_" + (type == "A" ? "Class" : type == "B" ? "RuleClass" : type == "C" ? "AgileClass" : "DefineClass"), current.ClassNo,
                        current.ClassName + " mark=" + (current.ClassMark ?? 0) + " cycle=" + (current.RuleCycle ?? 0),
                        name + " mark=" + (req.ClassMark ?? current.ClassMark ?? 0) + " cycle=" + (type == "B" ? daysSum : (current.RuleCycle ?? 0)),
                        "修改" + TypeName(type) + (subs != null ? "，子项差量保存" : string.Empty));
                    db.Commit();
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    if (ex.Message.IndexOf("PRIMARY", StringComparison.OrdinalIgnoreCase) >= 0 || ex.Message.IndexOf("UNIQUE", StringComparison.OrdinalIgnoreCase) >= 0)
                        return AttResult.Fail(409, Att.CodeShift, "班次数据冲突，保存失败，请刷新后重试");
                    throw;
                }
                var updated = LoadBase(db, current.ClassNo);
                return AttResult.Success(BuildDetail(db, updated), warnings.Count > 0 ? string.Join("；", warnings) : null, TypeName(type) + "已保存");
            }
        }

        private static void ApplySubDiff(SqlSession db, string type, string classNo, List<AttShiftSub> subs)
        {
            var existing = LoadSubRows(db, type, classNo);
            var keepIds = new HashSet<int>(subs.Where(s => s.IdKey.HasValue && s.IdKey.Value > 0).Select(s => s.IdKey.Value));
            if (type == "B")
            {
                foreach (var old in existing.Where(e => !keepIds.Contains(e.IdKey)))
                    db.Exec("DELETE FROM dbo.KQ_RuleClassSub WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@id", old.IdKey), SqlSession.P("@no", classNo));
            }
            else if (type == "C")
            {
                foreach (var old in existing.Where(e => !keepIds.Contains(e.IdKey)))
                    db.Exec("DELETE FROM dbo.KQ_AgileClassSub WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@id", old.IdKey), SqlSession.P("@no", classNo));
            }
            else
            {
                foreach (var old in existing.Where(e => !keepIds.Contains(e.IdKey)))
                    db.Exec("DELETE FROM dbo.KQ_DefineClassSub WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@id", old.IdKey), SqlSession.P("@no", classNo));
            }
            foreach (var s in subs)
            {
                if (s.IdKey.HasValue && s.IdKey.Value > 0)
                {
                    if (type == "B")
                        db.Exec("UPDATE dbo.KQ_RuleClassSub SET Shift_ClassNo=@c, Shift_Days=@d WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@c", s.ShiftClassNo), SqlSession.P("@d", s.ShiftDays ?? 0), SqlSession.P("@id", s.IdKey.Value), SqlSession.P("@no", classNo));
                    else if (type == "C")
                        db.Exec("UPDATE dbo.KQ_AgileClassSub SET Shift_ClassNo=@c WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@c", s.ShiftClassNo), SqlSession.P("@id", s.IdKey.Value), SqlSession.P("@no", classNo));
                    else
                    {
                        DateTime d; Att.IsDate(s.WorktimeDate, out d);
                        db.Exec("UPDATE dbo.KQ_DefineClassSub SET Worktime_Date=@d, OfWeek=@w, Day_ClassNo=@c WHERE ID_KEY=@id AND Class_No=@no",
                            SqlSession.P("@d", s.WorktimeDate), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", s.DayClassNo), SqlSession.P("@id", s.IdKey.Value), SqlSession.P("@no", classNo));
                    }
                }
                else
                {
                    if (type == "B") db.Exec("INSERT INTO dbo.KQ_RuleClassSub(Class_No, Shift_ClassNo, Shift_Days) VALUES (@no, @c, @d)", SqlSession.P("@no", classNo), SqlSession.P("@c", s.ShiftClassNo), SqlSession.P("@d", s.ShiftDays ?? 0));
                    else if (type == "C") db.Exec("INSERT INTO dbo.KQ_AgileClassSub(Class_No, Shift_ClassNo) VALUES (@no, @c)", SqlSession.P("@no", classNo), SqlSession.P("@c", s.ShiftClassNo));
                    else
                    {
                        DateTime d; Att.IsDate(s.WorktimeDate, out d);
                        db.Exec("INSERT INTO dbo.KQ_DefineClassSub(Class_No, Worktime_Date, OfWeek, Day_ClassNo) VALUES (@no, @d, @w, @c)",
                            SqlSession.P("@no", classNo), SqlSession.P("@d", s.WorktimeDate), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", s.DayClassNo));
                    }
                }
            }
        }

        /* ==================== 子项接口 ==================== */

        public static AttResult AddSubs(string classNo, AttShiftSaveRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, classNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次不存在或已被删除");
                if (current.ClassType == "A") return AttResult.Fail(409, Att.CodeShift, "正常班次没有子项；请通过班次保存接口维护段次");
                var existing = LoadSubRows(db, current.ClassType, current.ClassNo);
                var all = existing.Select(r => new AttShiftSub { IdKey = r.IdKey, ShiftClassNo = r.ShiftClassNo, ShiftDays = r.ShiftDays, WorktimeDate = r.WorktimeDate, DayClassNo = r.DayClassNo }).ToList();
                var newOnes = req != null && req.Subs != null && req.Subs.Count > 0 ? req.Subs : new List<AttShiftSub>();
                if (req != null && newOnes.Count == 0)
                {
                    // 单条模式：把请求体自身当子项；显式 XML/JSON 字段在 AttShiftSub 别名中
                    newOnes.Add(new AttShiftSub { ShiftClassNo = req.ClassType, ShiftDays = req.RuleCycle, WorktimeDate = req.StartDate, DayClassNo = req.ClassName });
                }
                if (newOnes.Count == 0) return AttResult.Fail(400, "40001", "请提供要新增的子项");
                foreach (var n in newOnes) { n.IdKey = null; all.Add(n); }
                List<AttShiftSub> normalized; int daysSum;
                var inv = ValidateSubs(db, current.ClassType, all, false, out normalized, out daysSum);
                if (inv != null) return inv;
                var addedCount = newOnes.Count;
                var toInsert = normalized.Skip(normalized.Count - addedCount).ToList();
                db.Begin();
                try
                {
                    foreach (var s in toInsert)
                    {
                        if (current.ClassType == "B") db.Exec("INSERT INTO dbo.KQ_RuleClassSub(Class_No, Shift_ClassNo, Shift_Days) VALUES (@no, @c, @d)", SqlSession.P("@no", current.ClassNo), SqlSession.P("@c", s.ShiftClassNo), SqlSession.P("@d", s.ShiftDays ?? 0));
                        else if (current.ClassType == "C") db.Exec("INSERT INTO dbo.KQ_AgileClassSub(Class_No, Shift_ClassNo) VALUES (@no, @c)", SqlSession.P("@no", current.ClassNo), SqlSession.P("@c", s.ShiftClassNo));
                        else
                        {
                            DateTime d; Att.IsDate(s.WorktimeDate, out d);
                            db.Exec("INSERT INTO dbo.KQ_DefineClassSub(Class_No, Worktime_Date, OfWeek, Day_ClassNo) VALUES (@no, @d, @w, @c)",
                                SqlSession.P("@no", current.ClassNo), SqlSession.P("@d", s.WorktimeDate), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", s.DayClassNo));
                        }
                    }
                    if (current.ClassType == "B")
                        db.Exec("UPDATE dbo.KQ_RuleClass SET Rule_Cycle=@c, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no", SqlSession.P("@c", daysSum), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                    Att.Audit(db, userNo, "shift", "add-sub", current.ClassNo, null, "subCount=" + existing.Count, "subCount=" + (existing.Count + toInsert.Count), "新增子项 " + toInsert.Count + " 条" + (current.ClassType == "B" ? "，循环天数回填为 " + daysSum : string.Empty));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                return AttResult.Success(BuildDetail(db, LoadBase(db, current.ClassNo)), null, "已新增 " + toInsert.Count + " 条子项");
            }
        }

        public static AttResult UpdateSub(string classNo, int idKey, AttShiftSaveRequest req, string userNo)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, classNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次不存在或已被删除");
                if (current.ClassType == "A") return AttResult.Fail(409, Att.CodeShift, "正常班次没有子项");
                var existing = LoadSubRows(db, current.ClassType, current.ClassNo);
                var target = existing.FirstOrDefault(x => x.IdKey == idKey);
                if (target == null) return AttResult.Fail(404, "40401", "子项不存在或不属于班次 " + current.ClassNo);

                AttShiftSub single = null;
                if (req.Subs != null && req.Subs.Count > 0) single = req.Subs[0];
                else if (req.ClassType != null || req.RuleCycle.HasValue || req.StartDate != null || req.ClassName != null)
                {
                    // 兼容单条请求体复用（ClassType=小班次, RuleCycle=天数, StartDate=日期, ClassName=日班次）
                    single = new AttShiftSub { ShiftClassNo = req.ClassType, ShiftDays = req.RuleCycle, WorktimeDate = req.StartDate, DayClassNo = req.ClassName };
                }
                if (single == null) return AttResult.Fail(400, "40001", "请提供要修改的子项内容");
                var merged = new AttShiftSub
                {
                    IdKey = idKey,
                    ShiftClassNo = single.ShiftClassNo ?? target.ShiftClassNo,
                    ShiftDays = single.ShiftDays ?? target.ShiftDays,
                    WorktimeDate = single.WorktimeDate ?? target.WorktimeDate,
                    DayClassNo = single.DayClassNo ?? target.DayClassNo,
                };
                var all = existing.Select(r => r.IdKey == idKey
                    ? merged
                    : new AttShiftSub { IdKey = r.IdKey, ShiftClassNo = r.ShiftClassNo, ShiftDays = r.ShiftDays, WorktimeDate = r.WorktimeDate, DayClassNo = r.DayClassNo }).ToList();
                List<AttShiftSub> normalized; int daysSum;
                var inv = ValidateSubs(db, current.ClassType, all, true, out normalized, out daysSum);
                if (inv != null) return inv;
                db.Begin();
                try
                {
                    if (current.ClassType == "B")
                        db.Exec("UPDATE dbo.KQ_RuleClassSub SET Shift_ClassNo=@c, Shift_Days=@d WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@c", merged.ShiftClassNo), SqlSession.P("@d", merged.ShiftDays ?? 0), SqlSession.P("@id", idKey), SqlSession.P("@no", current.ClassNo));
                    else if (current.ClassType == "C")
                        db.Exec("UPDATE dbo.KQ_AgileClassSub SET Shift_ClassNo=@c WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@c", merged.ShiftClassNo), SqlSession.P("@id", idKey), SqlSession.P("@no", current.ClassNo));
                    else
                    {
                        DateTime d; Att.IsDate(merged.WorktimeDate, out d);
                        db.Exec("UPDATE dbo.KQ_DefineClassSub SET Worktime_Date=@d, OfWeek=@w, Day_ClassNo=@c WHERE ID_KEY=@id AND Class_No=@no",
                            SqlSession.P("@d", merged.WorktimeDate), SqlSession.P("@w", ((int)d.DayOfWeek).ToString(CultureInfo.InvariantCulture)), SqlSession.P("@c", merged.DayClassNo), SqlSession.P("@id", idKey), SqlSession.P("@no", current.ClassNo));
                    }
                    if (current.ClassType == "B")
                        db.Exec("UPDATE dbo.KQ_RuleClass SET Rule_Cycle=@c, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no", SqlSession.P("@c", daysSum), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                    Att.Audit(db, userNo, "shift", "update-sub", current.ClassNo, "subId=" + idKey, merged.ShiftClassNo ?? target.ShiftClassNo, merged.ShiftClassNo ?? merged.DayClassNo, "修改子项" + (current.ClassType == "B" ? "，循环天数回填为 " + daysSum : string.Empty));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                return AttResult.Success(BuildDetail(db, LoadBase(db, current.ClassNo)), null, "子项已保存");
            }
        }

        public static AttResult DeleteSub(string classNo, int idKey, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, classNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次不存在或已被删除");
                if (current.ClassType == "A") return AttResult.Fail(409, Att.CodeShift, "正常班次没有子项");
                var existing = LoadSubRows(db, current.ClassType, current.ClassNo);
                var target = existing.FirstOrDefault(x => x.IdKey == idKey);
                if (target == null) return AttResult.Fail(404, "40401", "子项不存在或不属于班次 " + current.ClassNo);
                var all = existing.Where(x => x.IdKey != idKey).Select(r => new AttShiftSub { IdKey = r.IdKey, ShiftClassNo = r.ShiftClassNo, ShiftDays = r.ShiftDays, WorktimeDate = r.WorktimeDate, DayClassNo = r.DayClassNo }).ToList();
                List<AttShiftSub> normalized; int daysSum;
                var inv = ValidateSubs(db, current.ClassType, all, current.ClassType == "B" || current.ClassType == "C", out normalized, out daysSum);
                if (inv != null) return AttResult.Fail(409, Att.CodeShift, "不能删除该子项：删除后班次将没有可用子项（" + inv.Message + "）");
                db.Begin();
                try
                {
                    var table = current.ClassType == "B" ? "KQ_RuleClassSub" : current.ClassType == "C" ? "KQ_AgileClassSub" : "KQ_DefineClassSub";
                    var affected = db.Exec("DELETE FROM dbo." + table + " WHERE ID_KEY=@id AND Class_No=@no", SqlSession.P("@id", idKey), SqlSession.P("@no", current.ClassNo));
                    if (affected != 1) throw new InvalidOperationException("子项已被他人删除，请刷新后重试");
                    if (current.ClassType == "B")
                        db.Exec("UPDATE dbo.KQ_RuleClass SET Rule_Cycle=@c, User_No=@u, Update_Date=GETDATE() WHERE Class_No=@no", SqlSession.P("@c", daysSum), SqlSession.P("@u", Att.Cut(userNo, 20)), SqlSession.P("@no", current.ClassNo));
                    Att.Audit(db, userNo, "shift", "delete-sub", current.ClassNo, "subId=" + idKey, target.ShiftClassNo ?? target.DayClassNo, null, "删除子项" + (current.ClassType == "B" ? "，循环天数回填为 " + daysSum : string.Empty));
                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
                return AttResult.Success(BuildDetail(db, LoadBase(db, current.ClassNo)), null, "子项已删除");
            }
        }

        /* ==================== 删除 / 预览 ==================== */

        public static AttResult Delete(string classNo, AttConfirmRequest req, string userNo)
        {
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, classNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次不存在或已被删除");
                if (req == null || !string.Equals((req.ConfirmCode ?? string.Empty).Trim(), current.ClassNo, StringComparison.OrdinalIgnoreCase))
                    return AttResult.Fail(400, Att.CodeConfirm, "请输入班次编号[" + current.ClassNo + "]以确认删除");
                db.Begin();
                try
                {
                    // 事务内复核四表引用（带更新锁，防止检查与删除间被插入新引用）
                    int persons = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_Person WITH (UPDLOCK, HOLDLOCK) WHERE Class_No=@no", SqlSession.P("@no", current.ClassNo));
                    int ruleRefs = 0, agileRefs = 0, defineRefs = 0;
                    if (current.ClassType == "A")
                    {
                        ruleRefs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_RuleClassSub WITH (UPDLOCK, HOLDLOCK) WHERE Shift_ClassNo=@no", SqlSession.P("@no", current.ClassNo));
                        agileRefs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_AgileClassSub WITH (UPDLOCK, HOLDLOCK) WHERE Shift_ClassNo=@no", SqlSession.P("@no", current.ClassNo));
                        defineRefs = db.ScalarInt("SELECT COUNT(1) FROM dbo.KQ_DefineClassSub WITH (UPDLOCK, HOLDLOCK) WHERE Day_ClassNo=@no", SqlSession.P("@no", current.ClassNo));
                    }
                    var total = persons + ruleRefs + agileRefs + defineRefs;
                    if (total > 0)
                    {
                        db.Rollback();
                        return AttResult.Fail(409, Att.CodeShift,
                            "班次[" + current.ClassNo + " " + current.ClassName + "]仍被引用：人员 " + persons + " 人、规律班次 " + ruleRefs + " 处、灵活班次 " + agileRefs + " 处、自定义班次日历 " + defineRefs + " 处，禁止删除",
                            new { personCount = persons, ruleSubCount = ruleRefs, agileSubCount = agileRefs, defineSubCount = defineRefs, total = total });
                    }
                    if (current.ClassType == "B") db.Exec("DELETE FROM dbo.KQ_RuleClassSub WHERE Class_No=@no", SqlSession.P("@no", current.ClassNo));
                    else if (current.ClassType == "C") db.Exec("DELETE FROM dbo.KQ_AgileClassSub WHERE Class_No=@no", SqlSession.P("@no", current.ClassNo));
                    else if (current.ClassType == "D") db.Exec("DELETE FROM dbo.KQ_DefineClassSub WHERE Class_No=@no", SqlSession.P("@no", current.ClassNo));
                    var table = current.ClassType == "A" ? "KQ_Class" : current.ClassType == "B" ? "KQ_RuleClass" : current.ClassType == "C" ? "KQ_AgileClass" : "KQ_DefineClass";
                    var affected = db.Exec("DELETE FROM dbo." + table + " WHERE Class_No=@no", SqlSession.P("@no", current.ClassNo));
                    if (affected != 1) throw new InvalidOperationException("班次已被他人删除，请刷新后重试");
                    Att.Audit(db, userNo, "shift", "delete", table, current.ClassNo,
                        current.ClassNo + " " + current.ClassName + " type=" + current.ClassType, null,
                        "删除" + TypeName(current.ClassType) + "（引用检查：人员0、规律0、灵活0、自定义0）");
                    db.Commit();
                    return AttResult.Success(new { classNo = current.ClassNo, className = current.ClassName, message = "班次已删除" }, null, "班次已删除");
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        public static AttResult Preview(AttShiftPreviewRequest req)
        {
            if (req == null) return AttResult.Fail(400, "40001", "请求内容不能为空");
            using (var db = SqlAccess.Open())
            {
                var current = LoadBaseAny(db, req.ClassNo);
                if (current == null) return AttResult.Fail(404, "40401", "班次[" + (req.ClassNo ?? string.Empty).Trim() + "]不存在或已被删除");
                var days = req.Days.HasValue ? req.Days.Value : 31;
                if (days < 1 || days > 366) return AttResult.Fail(400, "40001", "预览天数必须在 1–366 之间");
                DateTime start = DateTime.Today;
                DateTime parsedStart = DateTime.Today;
                var startText = (req.StartDate ?? string.Empty).Trim();
                if (startText.Length > 0)
                {
                    if (!Att.IsDate(startText, out parsedStart)) return AttResult.Fail(400, "40001", "起始日期格式应为 yyyy-MM-dd");
                    start = parsedStart;
                }

                var normalClasses = new Dictionary<string, BaseRow>(StringComparer.OrdinalIgnoreCase);
                var normalSections = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in db.QueryRows("SELECT Class_No, Class_Name FROM dbo.KQ_Class ORDER BY Class_No"))
                {
                    var no = Att.Str(r["Class_No"]);
                    normalClasses[no] = new BaseRow { ClassNo = no, ClassName = Att.Str(r["Class_Name"]), ClassType = "A" };
                    var warn = new List<string>();
                    var secs = LoadSections(db, no, out warn);
                    normalSections[no] = secs.Select(s => (object)new { index = s.Index, inTime = s.InTime, outTime = s.OutTime, used = s.Used }).ToList();
                }

                var subs = LoadSubRows(db, current.ClassType, current.ClassNo);
                var items = new List<object>();
                // 规律班次：按 CS 三种轮班模式定位（uCalendarPreview.pas）
                //   0 按天数轮班：(date - StartDate).Days % cycle
                //   1 按月数轮班：(StartDate.Month - date.Month) % cycle
                //   2 在月内轮班：(date.Day - 1) % cycle
                DateTime classStart = start;
                var ruleMode = current.RuleMode ?? 0;
                if (current.ClassType == "B" && !Att.IsDate(current.StartDate ?? string.Empty, out classStart)) classStart = start;
                var cycleDays = subs.Sum(s => s.ShiftDays ?? 0);
                var subClasses = new List<object>();
                if (current.ClassType == "C")
                {
                    foreach (var s in subs)
                    {
                        BaseRow nc = null;
                        if (!string.IsNullOrEmpty(s.ShiftClassNo)) normalClasses.TryGetValue(s.ShiftClassNo, out nc);
                        subClasses.Add(new { classNo = s.ShiftClassNo, className = nc == null ? string.Empty : nc.ClassName });
                    }
                }
                for (var i = 0; i < days; i++)
                {
                    var date = start.AddDays(i);
                    string classNo = null;
                    if (current.ClassType == "A") classNo = current.ClassNo;
                    else if (current.ClassType == "B")
                    {
                        if (subs.Count > 0)
                        {
                            var pos = 0;
                            if (cycleDays > 0)
                            {
                                var raw = ruleMode == 1 ? (classStart.Month - date.Month)
                                        : ruleMode == 2 ? (date.Day - 1)
                                        : (date - classStart).Days;
                                pos = raw % cycleDays;
                                if (pos < 0) pos += cycleDays;
                            }
                            var acc = 0;
                            foreach (var s in subs)
                            {
                                var len = Math.Max(1, s.ShiftDays ?? 0);
                                if (pos < acc + len) { classNo = s.ShiftClassNo; break; }
                                acc += len;
                            }
                        }
                    }
                    else if (current.ClassType == "C")
                    {
                        // 灵活班次按当日打卡时间与子班次匹配得分取最佳，无法提前预览某天对应班次
                        // 此处不推算具体班次；仅返回可选子班次列表（subClasses）供前端展示
                        classNo = null;
                    }
                    else
                    {
                        var hit = subs.FirstOrDefault(s => string.Equals(s.WorktimeDate, Att.DateText(date), StringComparison.OrdinalIgnoreCase));
                        if (hit != null) classNo = hit.DayClassNo;
                    }
                    BaseRow nc = null;
                    if (classNo != null) normalClasses.TryGetValue(classNo, out nc);
                    items.Add(new
                    {
                        date = Att.DateText(date),
                        weekday = WeekdayText(date),
                        classNo = classNo,
                        className = current.ClassType == "C" ? "按打卡匹配" : (nc == null ? "未排班" : nc.ClassName),
                        sections = classNo != null && normalSections.ContainsKey(classNo) ? normalSections[classNo] : new List<object>(),
                    });
                }
                return AttResult.Success(new
                {
                    classNo = current.ClassNo, className = current.ClassName, classType = current.ClassType, typeName = TypeName(current.ClassType),
                    startDate = Att.DateText(start), days = days, items = items, subClasses = subClasses,
                    previewable = current.ClassType != "C",
                    ruleMode = ruleMode,
                });
            }
        }
    }
}

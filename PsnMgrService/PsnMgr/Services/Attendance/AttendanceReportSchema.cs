using PsnMgr.Bs;
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PsnMgrService.Services.Attendance
{
    public class KqMonthlyCalcRequest
    {
        public string Month { get; set; }
        public string DateBgn { get; set; }
        public string DateEnd { get; set; }
        public int? DeptId { get; set; }
        public List<int> DeptIds { get; set; }
        public List<int> PersonIds { get; set; }
        public bool Confirm { get; set; }
    }

    public class KqMonthlyAdjustRequest
    {
        public int PersonId { get; set; }
        public string Action { get; set; }
        public Dictionary<string, object> Changes { get; set; }
        public Dictionary<string, object> Values { get; set; }
        public string Reason { get; set; }
        public bool Confirm { get; set; }
    }

    public class KqYearTotalRequest
    {
        public List<string> Accounts { get; set; }
        public bool Confirm { get; set; }
    }

    /// <summary>KQ_Monthly / KQ_MonthlyHistory / KQ_ModifyMonthly / KQ_Yearly 共有的 78 数值列定义与 camelCase 键映射。</summary>
    public static class KqMonthlySchema
    {
        public class ColDef
        {
            public string Db { get; set; }
            public string Key { get; set; }
            public string Title { get; set; }
            public string Group { get; set; }
            public string Kind { get; set; } // float / times / small
            public bool Editable { get; set; }
        }

        public static readonly string[] PairPrefixes = { "MustWork", "FactWork", "AbsentWork", "Overtime", "Overrest", "Overholiday" };
        public static readonly string[] PairTitles = { "应出勤", "实出勤", "缺勤", "平常加班", "调休(休息日加班)", "节假日加班" };
        public static readonly string[] CustomLetters = { "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L" };

        private static List<ColDef> _all;

        public static string ToCamelKey(string col)
        {
            if (string.IsNullOrEmpty(col)) return col;
            var parts = col.Split('_');
            var result = new System.Text.StringBuilder();
            for (var i = 0; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p.Length == 0) continue;
                if (i == 0) result.Append(char.ToLowerInvariant(p[0])).Append(p.Substring(1));
                else result.Append(char.ToUpperInvariant(p[0])).Append(p.Substring(1));
            }
            return result.ToString();
        }

        public static List<ColDef> All()
        {
            if (_all != null) return _all;
            var list = new List<ColDef>();
            for (var i = 0; i < PairPrefixes.Length; i++)
            {
                list.Add(new ColDef { Db = PairPrefixes[i] + "_Hour", Key = ToCamelKey(PairPrefixes[i] + "_Hour"), Title = PairTitles[i] + "(时)", Group = PairTitles[i], Kind = "float", Editable = true });
                list.Add(new ColDef { Db = PairPrefixes[i] + "_Days", Key = ToCamelKey(PairPrefixes[i] + "_Days"), Title = PairTitles[i] + "(天)", Group = PairTitles[i], Kind = "float", Editable = true });
            }
            for (var i = 1; i <= 3; i++)
            {
                list.Add(new ColDef { Db = "Late" + i + "_Minute", Key = ToCamelKey("Late" + i + "_Minute"), Title = "迟到" + i + "(分)", Group = "迟到", Kind = "float", Editable = true });
                list.Add(new ColDef { Db = "Late" + i + "_Times", Key = ToCamelKey("Late" + i + "_Times"), Title = "迟到" + i + "(次)", Group = "迟到", Kind = "times", Editable = true });
            }
            for (var i = 1; i <= 3; i++)
            {
                list.Add(new ColDef { Db = "Early" + i + "_Minute", Key = ToCamelKey("Early" + i + "_Minute"), Title = "早退" + i + "(分)", Group = "早退", Kind = "float", Editable = true });
                list.Add(new ColDef { Db = "Early" + i + "_Times", Key = ToCamelKey("Early" + i + "_Times"), Title = "早退" + i + "(次)", Group = "早退", Kind = "times", Editable = true });
            }
            list.Add(new ColDef { Db = "TotalLate_Minute", Key = "totalLateMinute", Title = "迟到合计(分)", Group = "迟到", Kind = "float", Editable = false });
            list.Add(new ColDef { Db = "TotalLate_Times", Key = "totalLateTimes", Title = "迟到合计(次)", Group = "迟到", Kind = "times", Editable = false });
            list.Add(new ColDef { Db = "TotalEarly_Minute", Key = "totalEarlyMinute", Title = "早退合计(分)", Group = "早退", Kind = "float", Editable = false });
            list.Add(new ColDef { Db = "TotalEarly_Times", Key = "totalEarlyTimes", Title = "早退合计(次)", Group = "早退", Kind = "times", Editable = false });
            for (var j = 101; j <= 118; j++)
            {
                list.Add(new ColDef { Db = "J" + j + "_Hour", Key = "j" + j + "Hour", Title = "J" + j + "(时)", Group = "请假明细", Kind = "float", Editable = false });
                list.Add(new ColDef { Db = "J" + j + "_Days", Key = "j" + j + "Days", Title = "J" + j + "(天)", Group = "请假明细", Kind = "float", Editable = false });
            }
            list.Add(new ColDef { Db = "TotalLeave_Hour", Key = "totalLeaveHour", Title = "请假合计(时)", Group = "请假明细", Kind = "float", Editable = false });
            list.Add(new ColDef { Db = "TotalLeave_Days", Key = "totalLeaveDays", Title = "请假合计(天)", Group = "请假明细", Kind = "float", Editable = false });
            foreach (var l in CustomLetters)
                list.Add(new ColDef { Db = l, Key = l.ToLowerInvariant(), Title = l, Group = "自定义", Kind = "small", Editable = true });
            _all = list;
            return list;
        }

        public static List<ColDef> InsertColumns() => All().ToList(); // 不含 ID_KEY

        public static string[] InsertColNames()
        {
            return new[] { "Person_ID" }.Concat(All().Select(c => c.Db)).Concat(new[] { "Account_Code" }).ToArray();
        }

        public static bool IsTimes(string db) => All().FirstOrDefault(c => c.Db == db)?.Kind == "times";
        public static bool IsSmall(string db) => All().FirstOrDefault(c => c.Db == db)?.Kind == "small";

        public static List<string> CustomNames(SqlSession db)
        {
            var def = new List<string>();
            for (var i = 0; i < 12; i++) def.Add("记号" + CustomLetters[i] + "上班次数");
            try
            {
                var raw = KqCommon.ConfigStr(db, "Kq.Monthly.CustomNames", "");
                if (string.IsNullOrWhiteSpace(raw)) return def;
                var arr = KqCommon.JsonParse<List<string>>(raw, null);
                if (arr != null)
                    for (var i = 0; i < 12 && i < arr.Count; i++)
                        if (!string.IsNullOrWhiteSpace(arr[i])) def[i] = arr[i].Trim();
            }
            catch { }
            return def;
        }

        public static Dictionary<string, string> LeaveKindNames(SqlSession db)
        {
            var map = new Dictionary<string, string>();
            for (var j = 101; j <= 118; j++) map["J" + j] = "J" + j;
            foreach (var r in db.QueryRows("SELECT Kind_No, Kind_Name FROM dbo.KQ_LeaveKind"))
            {
                var code = Att.Trim(r["Kind_No"]).ToUpperInvariant();
                var name = Att.Trim(r["Kind_Name"]);
                if (code.Length > 0 && name.Length > 0) map[code] = name;
            }
            return map;
        }

        /// <summary>格式化数值列为 SQL 字面量（times 限 0–255、small 限 -32768–32767，其余 float）。</summary>
        public static string ValueLiteral(string col, double value)
        {
            if (IsTimes(col)) return ((int)Math.Max(0, Math.Min(255, Math.Round(value, MidpointRounding.AwayFromZero)))).ToString(CultureInfo.InvariantCulture);
            if (IsSmall(col)) return ((int)Math.Max(-32768, Math.Min(32767, Math.Round(value, MidpointRounding.AwayFromZero)))).ToString(CultureInfo.InvariantCulture);
            return Math.Round(value, 6, MidpointRounding.AwayFromZero).ToString("0.######", CultureInfo.InvariantCulture);
        }

        public static double ClampValue(string col, double v, bool rejectOverflow)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            if (IsTimes(col))
            {
                if (rejectOverflow && (v < 0 || v > 255)) throw new ArgumentOutOfRangeException(col, "次数必须在 0–255 之间");
                return Math.Max(0, Math.Min(255, Math.Round(v)));
            }
            if (IsSmall(col))
            {
                if (rejectOverflow && (v < -32768 || v > 32767)) throw new ArgumentOutOfRangeException(col, "自定义列数值超出范围");
                return Math.Max(-32768, Math.Min(32767, Math.Round(v)));
            }
            if (rejectOverflow && (v < -1000000 || v > 10000000)) throw new ArgumentOutOfRangeException(col, "数值超出合理范围");
            return v;
        }

        /// <summary>汇总 SQL 表达式：SUM 后防 tinyint/smallint 溢出。</summary>
        public static string SumSelectExpr(ColDef c)
        {
            if (c.Kind == "times") return "CONVERT(tinyint, CASE WHEN SUM(ISNULL([" + c.Db + "],0))>255 THEN 255 WHEN SUM(ISNULL([" + c.Db + "],0))<0 THEN 0 ELSE SUM(ISNULL([" + c.Db + "],0)) END) AS [" + c.Db + "]";
            if (c.Kind == "small") return "CONVERT(smallint, CASE WHEN SUM(ISNULL([" + c.Db + "],0))>32767 THEN 32767 WHEN SUM(ISNULL([" + c.Db + "],0))<-32768 THEN -32768 ELSE SUM(ISNULL([" + c.Db + "],0)) END) AS [" + c.Db + "]";
            return "SUM(ISNULL([" + c.Db + "],0)) AS [" + c.Db + "]";
        }
    }
}

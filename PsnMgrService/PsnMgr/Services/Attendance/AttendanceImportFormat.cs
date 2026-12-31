using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 文件导入自定义格式（独立于考勤机 CONFIG 的 C/T/D/J/F/SelfFormat 参数，存 BS_SysConfig 与作业快照）。
    /// 支持三种模式：standard（默认 卡号,日期,时刻,机号[,Data_Flag]）、selfFormat（CS 自定义格式串）、columnMap（分隔 CSV 指定列号）。
    /// </summary>
    public static class KqImportFormat
    {
        public const string ConfigKey = "KQ.ImportFormat";

        public class FormatConfig
        {
            public string Mode { get; set; }
            public string C { get; set; }
            public string T { get; set; }
            public string D { get; set; }
            public string J { get; set; }
            public string F { get; set; }
            public string SelfFormat { get; set; }
            public string Delimiter { get; set; }
            public int ColCard { get; set; }
            public int ColDate { get; set; }
            public int ColTime { get; set; }
            /// <summary>日期时间同列（0=未启用，>0 时从该列按空格/T 拆出日期与时间）</summary>
            public int ColDateTime { get; set; }
            public int ColMoc { get; set; }
            public int ColFlag { get; set; }
            public string DefaultMoc { get; set; }
            public int HeaderSkip { get; set; }
            public string MatchBy { get; set; }
            public string FMode { get; set; }
            public int FOn { get; set; }
            public int FOff { get; set; }
        }

        private sealed class ConfigWrapper
        {
            public FormatConfig Config { get; set; }
        }

        public static FormatConfig Default()
        {
            return new FormatConfig
            {
                Mode = "standard",
                C = "0000000000",
                T = "HH:MM",
                D = "YYYYMMDD",
                J = "00",
                F = "1/2",
                SelfFormat = "CTDJF",
                Delimiter = ",",
                ColCard = 1,
                ColDate = 2,
                ColTime = 3,
                ColDateTime = 0,
                ColMoc = 4,
                ColFlag = 0,
                DefaultMoc = "1",
                HeaderSkip = -1,
                MatchBy = "card",
                FMode = "ignore",
                FOn = 1,
                FOff = 2
            };
        }

        public static FormatConfig Normalize(FormatConfig cfg)
        {
            var d = Default();
            if (cfg == null) return d;
            var mode = (cfg.Mode ?? "").Trim().ToLowerInvariant();
            cfg.Mode = mode == "selfformat" ? "selfFormat" : (mode == "columnmap" ? "columnMap" : "standard");
            if (string.IsNullOrWhiteSpace(cfg.C)) cfg.C = d.C; else cfg.C = cfg.C.Trim();
            if (string.IsNullOrWhiteSpace(cfg.T)) cfg.T = d.T; else cfg.T = cfg.T.Trim();
            if (string.IsNullOrWhiteSpace(cfg.D)) cfg.D = d.D; else cfg.D = cfg.D.Trim();
            if (string.IsNullOrWhiteSpace(cfg.J)) cfg.J = d.J; else cfg.J = cfg.J.Trim();
            if (string.IsNullOrWhiteSpace(cfg.F)) cfg.F = d.F; else cfg.F = cfg.F.Trim();
            if (string.IsNullOrWhiteSpace(cfg.SelfFormat)) cfg.SelfFormat = d.SelfFormat; else cfg.SelfFormat = cfg.SelfFormat.Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(cfg.Delimiter)) cfg.Delimiter = d.Delimiter;
            if (cfg.ColCard <= 0) cfg.ColCard = d.ColCard;
            if (cfg.ColDate <= 0) cfg.ColDate = d.ColDate;
            if (cfg.ColTime <= 0) cfg.ColTime = d.ColTime;
            if (cfg.ColDateTime < 0 || cfg.ColDateTime > 99) cfg.ColDateTime = 0;
            if (cfg.ColMoc < 0) cfg.ColMoc = d.ColMoc;
            if (cfg.ColFlag < 0) cfg.ColFlag = 0;
            if (string.IsNullOrWhiteSpace(cfg.DefaultMoc)) cfg.DefaultMoc = d.DefaultMoc; else cfg.DefaultMoc = cfg.DefaultMoc.Trim();
            if (cfg.HeaderSkip < -1 || cfg.HeaderSkip > 1000) cfg.HeaderSkip = -1;
            cfg.MatchBy = string.Equals(cfg.MatchBy, "personNo", StringComparison.OrdinalIgnoreCase) ? "personNo" : "card";
            var fm = (cfg.FMode ?? "").Trim().ToLowerInvariant();
            cfg.FMode = fm == "raw" ? "raw" : (fm == "map" ? "map" : "ignore");
            if (cfg.FOn < 0 || cfg.FOn > 32767) cfg.FOn = d.FOn;
            if (cfg.FOff < 0 || cfg.FOff > 32767) cfg.FOff = d.FOff;
            return cfg;
        }

        public static bool Validate(FormatConfig cfg, out string error)
        {
            error = null;
            if (cfg == null) { error = "格式配置为空"; return false; }
            if (cfg.Mode != "standard" && cfg.Mode != "selfFormat" && cfg.Mode != "columnMap")
            { error = "格式模式须为 standard、selfFormat 或 columnMap"; return false; }
            if (cfg.MatchBy != "card" && cfg.MatchBy != "personNo")
            { error = "人员匹配依据须为 card 或 personNo"; return false; }
            if (cfg.FMode != "ignore" && cfg.FMode != "raw" && cfg.FMode != "map")
            { error = "标志处理方式非法"; return false; }
            if (cfg.HeaderSkip < -1 || cfg.HeaderSkip > 1000)
            { error = "表头跳过行数须为 -1（自动）或 0–1000"; return false; }
            if (cfg.FOn < 0 || cfg.FOn > 32767 || cfg.FOff < 0 || cfg.FOff > 32767)
            { error = "上下班映射的 Data_Flag 取值须在 0–32767 之间"; return false; }

            if (cfg.Mode == "selfFormat")
            {
                if (string.IsNullOrWhiteSpace(cfg.C) || !Regex.IsMatch(cfg.C, @"^[09]{1,12}$"))
                { error = "卡号格式 C 仅允许 0 或 9，长度 1–12 位"; return false; }
                if (string.IsNullOrWhiteSpace(cfg.J) || !Regex.IsMatch(cfg.J, @"^[09]{1,3}$"))
                { error = "机号格式 J 仅允许 0 或 9，长度 1–3 位"; return false; }
                if (string.IsNullOrWhiteSpace(cfg.T) || cfg.T.Length > 14 || !Regex.IsMatch(cfg.T, @"^[HhMmSs:\-./ ]+$")
                    || cfg.T.IndexOf('H') < 0 && cfg.T.IndexOf('h') < 0 || cfg.T.IndexOf('M') < 0 && cfg.T.IndexOf('m') < 0)
                { error = "时间格式 T 须含 H 与 M（如 HHMM、HH:MM、HHMMSS）"; return false; }
                if (string.IsNullOrWhiteSpace(cfg.D) || cfg.D.Length > 14 || !Regex.IsMatch(cfg.D, @"^[YyMmDd:\-./ ]+$")
                    || (cfg.D.IndexOf('Y') < 0 && cfg.D.IndexOf('y') < 0)
                    || (cfg.D.IndexOf('M') < 0 && cfg.D.IndexOf('m') < 0)
                    || (cfg.D.IndexOf('D') < 0 && cfg.D.IndexOf('d') < 0))
                { error = "日期格式 D 须含 Y、M、D（如 YYYYMMDD、YYYY-MM-DD）"; return false; }
                if (string.IsNullOrWhiteSpace(cfg.F) || cfg.F.Length < 3 || cfg.F[0] == cfg.F[2] || char.IsWhiteSpace(cfg.F[0]) || char.IsWhiteSpace(cfg.F[2]))
                { error = "上/下班标志 F 须至少 3 个字符且第 1、3 位不同（如 1/2：上班=1、下班=2）"; return false; }
                if (string.IsNullOrWhiteSpace(cfg.SelfFormat) || cfg.SelfFormat.Length > 60)
                { error = "记录格式 SelfFormat 不能为空且不超过 60 个字符"; return false; }

                var seen = new HashSet<char>();
                foreach (var ch in cfg.SelfFormat)
                {
                    if ("CTDJF".IndexOf(ch) >= 0)
                    {
                        if (!seen.Add(ch)) { error = "记录格式 SelfFormat 中字段 " + ch + " 重复"; return false; }
                    }
                    else if (char.IsControl(ch) && ch != '\t')
                    { error = "记录格式 SelfFormat 含非法控制字符"; return false; }
                }
                if (!seen.Contains('C') || !seen.Contains('D') || !seen.Contains('T'))
                { error = "记录格式 SelfFormat 必须包含卡号 C、日期 D、时间 T"; return false; }

                var tokens = TokenizeSelfFormat(cfg.SelfFormat);
                for (var i = 0; i < tokens.Count; i++)
                {
                    if (!tokens[i].IsField) continue;
                    var touchPrevField = i > 0 && tokens[i - 1].IsField;
                    var touchNextField = i + 1 < tokens.Count && tokens[i + 1].IsField;
                    if (touchPrevField || touchNextField)
                    {
                        // 与相邻字段直接相接（无分隔字符）时，C/J 必须为含 0 的定宽模板
                        if (tokens[i].Text == "C" && !cfg.C.Contains("0"))
                        { error = "卡号 C 与其他字段紧挨着（无分隔字符）时，卡号格式 C 必须含 0（定宽补零）"; return false; }
                        if (tokens[i].Text == "J" && !cfg.J.Contains("0"))
                        { error = "机号 J 与其他字段紧挨着（无分隔字符）时，机号格式 J 必须含 0（定宽补零）"; return false; }
                    }
                }
            }

            if (cfg.Mode == "columnMap")
            {
                if (string.IsNullOrEmpty(cfg.Delimiter)) { error = "分隔符不能为空（可用 , 或 \\t 表示制表符）"; return false; }
                if (cfg.ColCard < 1 || cfg.ColCard > 99)
                { error = "编号列号须为 1–99 的整数（从第 1 列开始）"; return false; }
                if (cfg.ColDateTime < 0 || cfg.ColDateTime > 99)
                { error = "日期时间列号须为 0–99（0 表示未启用）"; return false; }
                if (cfg.ColDateTime == 0 && (cfg.ColDate < 1 || cfg.ColDate > 99 || cfg.ColTime < 1 || cfg.ColTime > 99))
                { error = "日期列与时间列号须为 1–99 的整数（从第 1 列开始）"; return false; }
                if (cfg.ColMoc < 0 || cfg.ColMoc > 99 || cfg.ColFlag < 0 || cfg.ColFlag > 99)
                { error = "机号列与标志列列号须为 0–99（0 表示不映射）"; return false; }
                var cols = cfg.ColDateTime > 0
                    ? new List<int> { cfg.ColCard, cfg.ColDateTime }
                    : new List<int> { cfg.ColCard, cfg.ColDate, cfg.ColTime };
                if (cfg.ColMoc > 0) cols.Add(cfg.ColMoc);
                if (cfg.ColFlag > 0 && cfg.FMode != "ignore") cols.Add(cfg.ColFlag);
                if (cols.Count != cols.Distinct().Count()) { error = "编号/日期/时间/机号/标志列的列号不能重复"; return false; }
                if (cfg.ColMoc == 0)
                {
                    if (!Regex.IsMatch(cfg.DefaultMoc ?? "", @"^\d{1,3}$") || int.Parse(cfg.DefaultMoc) > 999 || int.Parse(cfg.DefaultMoc) < 1)
                    { error = "未指定机号列时，默认机号须为 1–999 的整数"; return false; }
                }
            }
            return true;
        }

        private sealed class Token
        {
            public bool IsField;
            public string Text;
        }

        private static List<Token> TokenizeSelfFormat(string sf)
        {
            var list = new List<Token>();
            if (string.IsNullOrEmpty(sf)) return list;
            var lit = new StringBuilder();
            foreach (var ch in sf)
            {
                if ("CTDJF".IndexOf(ch) >= 0)
                {
                    if (lit.Length > 0) { list.Add(new Token { IsField = false, Text = lit.ToString() }); lit.Length = 0; }
                    list.Add(new Token { IsField = true, Text = ch.ToString() });
                }
                else lit.Append(ch);
            }
            if (lit.Length > 0) list.Add(new Token { IsField = false, Text = lit.ToString() });
            return list;
        }

        private static string BuildSelfFormatPattern(FormatConfig cfg)
        {
            var sb = new StringBuilder("^\\s*");
            var tokens = TokenizeSelfFormat(cfg.SelfFormat);
            for (var i = 0; i < tokens.Count; i++)
            {
                var tk = tokens[i];
                if (!tk.IsField)
                {
                    sb.Append(tk.Text.All(char.IsWhiteSpace) ? @"\s+" : Regex.Escape(tk.Text));
                    continue;
                }
                var group = tk.Text.ToLowerInvariant();
                var pureCompact = tokens.All(t => t.IsField);
                if (!pureCompact)
                {
                    sb.Append("(?<").Append(group).Append(">.+?)");
                }
                else
                {
                    switch (tk.Text)
                    {
                        case "C": sb.Append("(?<c>.{").Append(cfg.C.Length).Append("})"); break;
                        case "D": sb.Append("(?<d>.{").Append(cfg.D.Length).Append("})"); break;
                        case "T": sb.Append("(?<t>.{").Append(cfg.T.Length).Append("})"); break;
                        case "J": sb.Append("(?<j>.{").Append(cfg.J.Length).Append("})"); break;
                        case "F": sb.Append("(?<f>.?)"); break;
                    }
                }
            }
            sb.Append("\\s*$");
            return sb.ToString();
        }

        private static char ResolveDelimiter(FormatConfig cfg, string firstLine)
        {
            var d = cfg.Delimiter ?? ",";
            if (d == "auto" || d == "自动")
            {
                if ((firstLine ?? "").Contains(',')) return ',';
                if ((firstLine ?? "").Contains('\t')) return '\t';
                if ((firstLine ?? "").Contains(';')) return ';';
                if ((firstLine ?? "").Contains('|')) return '|';
                return ' ';
            }
            if (d == "\\t" || d == "tab" || d == "TAB") return '\t';
            return d[0];
        }

        /// <summary>单行分隔切分（支持双引号包裹与 "" 转义；空格分隔时合并连续空格，其余保留空列以保持列位）。</summary>
        public static List<string> SplitCsvLine(string line, char sep)
        {
            var list = new List<string>();
            if (line == null) return list;
            var field = new StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(ch);
                }
                else
                {
                    if (ch == '"') inQuotes = true;
                    else if (ch == sep)
                    {
                        list.Add(field.ToString());
                        field.Length = 0;
                    }
                    else field.Append(ch);
                }
            }
            list.Add(field.ToString());
            if (sep == ' ') list = list.Where(x => x.Trim().Length > 0).ToList();
            return list;
        }

        private static string Unquote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
                return s.Substring(1, s.Length - 2).Trim();
            return s;
        }

        private static string NumKey(string code)
        {
            var digits = new string((code ?? "").Where(char.IsDigit).ToArray());
            if (digits.Length == 0) return code ?? "";
            var t = digits.TrimStart('0');
            return t.Length == 0 ? "0" : t;
        }

        private static bool NormTime(string raw, string mask, out string hhmm, out string err)
        {
            hhmm = null; err = null;
            var s = Unquote(raw);
            if (s.Length == 0) { err = "时间为空"; return false; }
            int h = -1, m = -1, sec = 0;
            var m1 = Regex.Match(s, @"^(\d{1,2})[:：.\-](\d{1,2})(?:[:：.\-](\d{1,2}))?$");
            if (m1.Success)
            {
                h = int.Parse(m1.Groups[1].Value, CultureInfo.InvariantCulture);
                m = int.Parse(m1.Groups[2].Value, CultureInfo.InvariantCulture);
                if (m1.Groups[3].Success) sec = int.Parse(m1.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            else if (Regex.IsMatch(s, @"^\d{3,6}$"))
            {
                var mk = mask ?? "HHMM";
                var hIdx = mk.IndexOf('H'); if (hIdx < 0) hIdx = mk.IndexOf('h');
                var mIdx = mk.IndexOf('M'); if (mIdx < 0) mIdx = mk.IndexOf('m');
                if (hIdx >= 0 && mIdx > hIdx && s.Length >= mk.Length && mk.Substring(hIdx, 2).Length == 2)
                {
                    int.TryParse(s.Substring(hIdx, 2), out h);
                    int.TryParse(s.Substring(mIdx, 2), out m);
                }
                else if (s.Length == 3) { h = int.Parse(s.Substring(0, 1)); m = int.Parse(s.Substring(1, 2)); }
                else { h = int.Parse(s.Substring(0, 2)); m = int.Parse(s.Substring(2, 2)); }
            }
            else { err = "时间格式非法：" + s; return false; }
            if (h < 0 || h > 23 || m < 0 || m > 59 || sec < 0 || sec > 59) { err = "时间超出范围（00:00–23:59）：" + s; return false; }
            hhmm = h.ToString("00", CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture);
            return true;
        }

        private static bool NormDate(string raw, string mask, out string dateText, out DateTime dt, out string err)
        {
            dateText = null; dt = default(DateTime); err = null;
            var s = Unquote(raw);
            if (s.Length == 0) { err = "日期为空"; return false; }
            int y = 0, m = 0, d = 0;
            var m1 = Regex.Match(s, @"^(\d{4})[-/.年](\d{1,2})[-/.月](\d{1,2})日?$");
            if (m1.Success)
            {
                y = int.Parse(m1.Groups[1].Value, CultureInfo.InvariantCulture);
                m = int.Parse(m1.Groups[2].Value, CultureInfo.InvariantCulture);
                d = int.Parse(m1.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            else if ((m1 = Regex.Match(s, @"^(\d{2})[-/.](\d{1,2})[-/.](\d{1,2})$")).Success)
            {
                y = 2000 + int.Parse(m1.Groups[1].Value, CultureInfo.InvariantCulture);
                m = int.Parse(m1.Groups[2].Value, CultureInfo.InvariantCulture);
                d = int.Parse(m1.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            else if (Regex.IsMatch(s, @"^\d{6}(\d{2})?$"))
            {
                var mk = mask ?? "YYYYMMDD";
                var yIdx = mk.IndexOf('Y'); if (yIdx < 0) yIdx = mk.IndexOf('y');
                var yLen = mk.ToUpperInvariant().Contains("YYYY") ? 4 : 2;
                var mIdx = mk.IndexOf('M'); if (mIdx < 0) mIdx = mk.IndexOf('m');
                var dIdx = mk.IndexOf('D'); if (dIdx < 0) dIdx = mk.IndexOf('d');
                if (yIdx >= 0 && mIdx > yIdx && dIdx > mIdx && s.Length >= yIdx + yLen && s.Length >= mIdx + 2 && s.Length >= dIdx + 2)
                {
                    int.TryParse(s.Substring(yIdx, yLen), out y);
                    int.TryParse(s.Substring(mIdx, 2), out m);
                    int.TryParse(s.Substring(dIdx, 2), out d);
                    if (yLen == 2) y += 2000;
                }
                else if (s.Length == 6) { y = 2000 + int.Parse(s.Substring(0, 2)); m = int.Parse(s.Substring(2, 2)); d = int.Parse(s.Substring(4, 2)); }
            }
            if (!DateTime.TryParseExact(y.ToString("0000", CultureInfo.InvariantCulture) + "-" + m.ToString("00", CultureInfo.InvariantCulture) + "-" + d.ToString("00", CultureInfo.InvariantCulture),
                "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            { err = "日期格式非法或不存在该日期：" + s; return false; }
            dateText = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return true;
        }

        private static bool NormMoc(string raw, string defaultMoc, out string moc, out string err)
        {
            moc = null; err = null;
            var s = Unquote(raw);
            if (s.Length == 0) s = defaultMoc ?? "1";
            if (!Regex.IsMatch(s, @"^\d{1,6}$")) { err = "机号须为数字：" + s; return false; }
            var n = long.Parse(s, CultureInfo.InvariantCulture);
            if (n < 1 || n > 999) { err = "机号须为 1–999 的整数：" + s; return false; }
            moc = n.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        private static string FlagOn(FormatConfig cfg) { return cfg.F.Length > 0 ? cfg.F[0].ToString() : "1"; }
        private static string FlagOff(FormatConfig cfg) { return cfg.F.Length > 2 ? cfg.F[2].ToString() : "2"; }

        private static bool ResolveFlag(string fRaw, FormatConfig cfg, out int flag, out string err)
        {
            flag = 0; err = null;
            if (cfg.FMode == "ignore") return true;
            var s = Unquote(fRaw);
            if (s.Length == 0) return true;
            if (cfg.FMode == "raw")
            {
                if (!int.TryParse(s, out flag) || flag < 0 || flag > 32767) { err = "Data_Flag 须为 0–32767 整数，当前值：" + s; flag = 0; return false; }
                return true;
            }
            if (s == FlagOn(cfg)) { flag = cfg.FOn; return true; }
            if (s == FlagOff(cfg)) { flag = cfg.FOff; return true; }
            err = "上下班标志无法识别（配置上班=" + FlagOn(cfg) + "、下班=" + FlagOff(cfg) + "，当前值：" + s + "）";
            return false;
        }

        private sealed class PersonEntry
        {
            public int PersonId;
            public string PersonNo;
            public string CardNo;
        }

        private sealed class PersonLookup
        {
            public readonly Dictionary<string, PersonEntry> CardExact = new Dictionary<string, PersonEntry>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, PersonEntry> CardNum = new Dictionary<string, PersonEntry>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, PersonEntry> PnoExact = new Dictionary<string, PersonEntry>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, PersonEntry> PnoNum = new Dictionary<string, PersonEntry>(StringComparer.OrdinalIgnoreCase);
        }

        private static PersonLookup LoadPersonLookup(SqlSession db)
        {
            var lk = new PersonLookup();
            var rows = db.QueryRows("SELECT Person_ID, Person_No, Card_No FROM dbo.ST_Person WHERE (ISNULL(Card_No,'')<>'' OR ISNULL(Person_No,'')<>'') ORDER BY CASE WHEN ISNULL(Is_Del,0)=0 THEN 0 ELSE 1 END, Person_ID");
            foreach (var r in rows)
            {
                var e = new PersonEntry { PersonId = Att.Int(r["Person_ID"]), PersonNo = Att.Trim(r["Person_No"]), CardNo = Att.Trim(r["Card_No"]) };
                if (e.CardNo.Length > 0)
                {
                    if (!lk.CardExact.ContainsKey(e.CardNo)) lk.CardExact[e.CardNo] = e;
                    var k = NumKey(e.CardNo);
                    if (!lk.CardNum.ContainsKey(k)) lk.CardNum[k] = e;
                }
                if (e.PersonNo.Length > 0)
                {
                    if (!lk.PnoExact.ContainsKey(e.PersonNo)) lk.PnoExact[e.PersonNo] = e;
                    var k = NumKey(e.PersonNo);
                    if (!lk.PnoNum.ContainsKey(k)) lk.PnoNum[k] = e;
                }
            }
            return lk;
        }

        private static string GetCol(List<string> cols, int oneBased)
        {
            if (oneBased <= 0 || oneBased > cols.Count) return "";
            return cols[oneBased - 1] ?? "";
        }

        private static bool IsHeaderLine(string line)
        {
            var s = (line ?? "").ToLowerInvariant();
            return s.IndexOf("卡", StringComparison.Ordinal) >= 0 || s.IndexOf("日期", StringComparison.Ordinal) >= 0
                || s.IndexOf("时间", StringComparison.Ordinal) >= 0 || s.IndexOf("工号", StringComparison.Ordinal) >= 0
                || s.Contains("card") || s.Contains("date") || s.Contains("moc_no");
        }

        public static string Summary(FormatConfig cfg)
        {
            if (cfg == null || cfg.Mode == "standard") return "标准 CSV/TXT（卡号,日期,时刻,机号[,Data_Flag]）";
            if (cfg.Mode == "selfFormat") return "自定义格式串 " + cfg.SelfFormat + "（C=" + cfg.C + "，T=" + cfg.T + "，D=" + cfg.D + "，J=" + cfg.J + "）";
            var dtPart = cfg.ColDateTime > 0
                ? "日期时间第 " + cfg.ColDateTime + " 列"
                : "日期第 " + cfg.ColDate + " 列，时间第 " + cfg.ColTime + " 列";
            return "分隔 CSV 列映射（" + (cfg.MatchBy == "personNo" ? "工号" : "卡号") + "第 " + cfg.ColCard + " 列，" + dtPart + "，机号 " + (cfg.ColMoc > 0 ? "第 " + cfg.ColMoc + " 列" : "默认 " + cfg.DefaultMoc) + "）";
        }

        /// <summary>自定义格式解析（selfFormat / columnMap），失败信息写入 result.Errors。</summary>
        public static KqDataImport.ParsedImport ParseCustom(SqlSession db, string content, FormatConfig cfg,
            bool validateAccountRange, string accBgn, string accEnd)
        {
            var result = new KqDataImport.ParsedImport();
            cfg = Normalize(cfg);
            string verr;
            if (!Validate(cfg, out verr))
            {
                result.FormatFatal = true; result.FatalReason = verr;
                return result;
            }

            Regex sfRegex = null;
            if (cfg.Mode == "selfFormat")
                sfRegex = new Regex(BuildSelfFormatPattern(cfg), RegexOptions.CultureInvariant | RegexOptions.Singleline);

            var rawLines = (content ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var lines = new List<KeyValuePair<int, string>>();
            for (var i = 0; i < rawLines.Length; i++)
            {
                if (rawLines[i].Trim().Length > 0) lines.Add(new KeyValuePair<int, string>(i + 1, rawLines[i]));
            }
            if (lines.Count == 0)
            {
                result.FormatFatal = true; result.FatalReason = "未解析到任何数据行";
                return result;
            }

            var skip = cfg.HeaderSkip;
            if (skip < 0) skip = IsHeaderLine(lines[0].Value) ? 1 : 0;
            if (skip > lines.Count) skip = lines.Count;

            var lk = LoadPersonLookup(db);
            char delim = ResolveDelimiter(cfg, lines[0].Value);
            DateTime minDt = DateTime.MaxValue, maxDt = DateTime.MinValue;

            for (var i = skip; i < lines.Count; i++)
            {
                var lineNo = lines[i].Key;
                var raw = lines[i].Value;
                result.TotalLines++;

                string codeRaw = "", dateRaw = "", timeRaw = "", mocRaw = "", fRaw = "";
                string errMsg = null;

                if (cfg.Mode == "selfFormat")
                {
                    var m = sfRegex.Match(raw);
                    if (!m.Success) errMsg = "行内容与 SelfFormat 格式串不匹配";
                    else
                    {
                        if (m.Groups["c"].Success) codeRaw = m.Groups["c"].Value;
                        if (m.Groups["d"].Success) dateRaw = m.Groups["d"].Value;
                        if (m.Groups["t"].Success) timeRaw = m.Groups["t"].Value;
                        if (m.Groups["j"].Success) mocRaw = m.Groups["j"].Value;
                        if (m.Groups["f"].Success) fRaw = m.Groups["f"].Value;
                        if (!cfg.SelfFormat.Contains("J")) mocRaw = cfg.DefaultMoc;
                    }
                }
                else
                {
                    var cols = SplitCsvLine(raw, delim);
                    codeRaw = GetCol(cols, cfg.ColCard);
                    mocRaw = cfg.ColMoc > 0 ? GetCol(cols, cfg.ColMoc) : cfg.DefaultMoc;
                    fRaw = cfg.ColFlag > 0 ? GetCol(cols, cfg.ColFlag) : "";
                    if (cfg.ColDateTime > 0)
                    {
                        var dtCell = Unquote(GetCol(cols, cfg.ColDateTime));
                        var dm = Regex.Match(dtCell, @"^(\S+)[T\s]+(\S+)$");
                        if (dm.Success) { dateRaw = dm.Groups[1].Value; timeRaw = dm.Groups[2].Value; }
                        else
                        {
                            dateRaw = dtCell; timeRaw = "";
                            if (dtCell.Length > 0) errMsg = "日期时间列须为\"日期 时间\"格式（如 2026-12-15 08:30:00）：" + dtCell;
                        }
                    }
                    else { dateRaw = GetCol(cols, cfg.ColDate); timeRaw = GetCol(cols, cfg.ColTime); }
                    var maxCol = cfg.ColDateTime > 0 ? cfg.ColDateTime : Math.Max(cfg.ColCard, Math.Max(cfg.ColDate, cfg.ColTime));
                    if (cfg.ColMoc > maxCol) maxCol = cfg.ColMoc;
                    if (cfg.FMode != "ignore" && cfg.ColFlag > maxCol) maxCol = cfg.ColFlag;
                    if (cols.Count < maxCol)
                        errMsg = "列数不足（需到第 " + maxCol + " 列，本行共 " + cols.Count + " 列）";
                }

                var card = Unquote(codeRaw).Replace(" ", "");
                var moc = "";
                var flag = 0;
                var date = "";
                DateTime dt = default(DateTime);
                var hhmm = "";
                DateTime bdt = default(DateTime);

                if (errMsg == null)
                {
                    if (card.Length == 0) errMsg = cfg.MatchBy == "personNo" ? "人员编号为空" : "卡号为空";
                    else if (cfg.MatchBy == "card" && !Regex.IsMatch(card, @"^\d+$")) errMsg = "卡号含非数字字符：" + card;
                    else if (cfg.MatchBy == "card" && card.TrimStart('0').Length == 0) errMsg = "卡号不能全为 0";
                    else if (cfg.MatchBy == "card" && card.TrimStart('0').Length > 12) errMsg = "卡号超过 12 位";
                    else if (!NormDate(dateRaw, cfg.D, out date, out dt, out errMsg)) { }
                    else if (!NormTime(timeRaw, cfg.T, out hhmm, out errMsg)) { }
                    else if (!NormMoc(mocRaw, cfg.DefaultMoc, out moc, out errMsg)) { }
                    else if (!ResolveFlag(fRaw, cfg, out flag, out errMsg)) { }
                }

                int? pid = null;
                if (errMsg == null)
                {
                    if (cfg.MatchBy == "personNo")
                    {
                        PersonEntry pe;
                        if (!lk.PnoExact.TryGetValue(card, out pe) && !lk.PnoNum.TryGetValue(NumKey(card), out pe))
                            errMsg = "人员编号不存在：" + card;
                        else if (string.IsNullOrWhiteSpace(pe.CardNo)) errMsg = "该人员未登记卡号（人员编号 " + card + "）";
                        else { pid = pe.PersonId; card = pe.CardNo; }
                    }
                    else
                    {
                        PersonEntry pe;
                        if (lk.CardExact.TryGetValue(card, out pe) || lk.CardNum.TryGetValue(NumKey(card), out pe))
                        { pid = pe.PersonId; card = pe.CardNo; }
                        else if (card.Length > 12) card = card.Substring(card.Length - 12);
                    }
                }

                if (errMsg == null && validateAccountRange)
                {
                    if (!string.IsNullOrWhiteSpace(accBgn) && string.CompareOrdinal(date, accBgn) < 0) errMsg = "日期超出当前账套开始日期(" + accBgn + ")";
                    else if (!string.IsNullOrWhiteSpace(accEnd) && string.CompareOrdinal(date, accEnd) > 0) errMsg = "日期超出当前账套结束日期(" + accEnd + ")";
                }

                if (errMsg != null)
                {
                    result.Errors.Add(new { lineNo, reason = errMsg, message = errMsg, raw });
                    result.BadRawLines.Add(lineNo + ": " + raw + "（" + errMsg + "）");
                    continue;
                }

                DateTime.TryParseExact(date + " " + hhmm, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out bdt);
                if (bdt < minDt) minDt = bdt;
                if (bdt > maxDt) maxDt = bdt;
                result.Valid.Add(new KqDataImport.ImportRow
                {
                    LineNo = lineNo,
                    CardNo = card,
                    BrushDate = date,
                    BrushTime = hhmm,
                    MocNo = moc,
                    DataFlag = flag,
                    BrushDateTime = bdt,
                    PersonId = pid,
                    RawLine = raw
                });
            }
            return result;
        }

        /* ==================== 配置读写（BS_SysConfig，不写考勤机 CONFIG） ==================== */

        public static FormatConfig LoadSavedOrDefault(SqlSession db, out bool saved)
        {
            saved = false;
            try
            {
                var val = db.Scalar("SELECT Config_Value FROM dbo.BS_SysConfig WHERE Config_Key=@k", SqlSession.P("@k", ConfigKey));
                var json = val == null ? "" : Att.Trim(val);
                if (json.Length == 0) return Default();
                var cfg = KqCommon.JsonParse<FormatConfig>(json, null);
                if (cfg == null) return Default();
                cfg = Normalize(cfg);
                string err;
                if (!Validate(cfg, out err)) return Default();
                saved = true;
                return cfg;
            }
            catch { return Default(); }
        }

        public static FormatConfig ResolveForRequest(SqlSession db, string formatJson, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(formatJson))
            {
                bool saved;
                return LoadSavedOrDefault(db, out saved);
            }
            var cfg = KqCommon.JsonParse<FormatConfig>(formatJson, null);
            if (cfg == null) { error = "格式配置 JSON 无法解析"; return null; }
            cfg = Normalize(cfg);
            if (!Validate(cfg, out error)) return null;
            return cfg;
        }

        public static AttResult GetConfig(string accountHeader)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx);
                if (err != null) return err;
                bool saved;
                var cfg = LoadSavedOrDefault(db, out saved);
                return AttResult.Success(new { config = cfg, saved, defaults = Default(), summary = Summary(cfg), storage = "BS_SysConfig:" + ConfigKey });
            }
        }

        public static AttResult SaveConfig(string accountHeader, string userNo, string bodyJson)
        {
            using (var db = KqCommon.OpenDb())
            {
                var err = KqCommon.RequireAccount(db, accountHeader, false, out var ctx);
                if (err != null) return err;
                if (string.IsNullOrWhiteSpace(bodyJson))
                    return KqCommon.Err(400, "41007", "格式配置内容为空");
                var cfg = KqCommon.JsonParse<FormatConfig>(bodyJson, null);
                if (cfg == null || string.IsNullOrWhiteSpace(cfg.Mode))
                {
                    var wrap = KqCommon.JsonParse<ConfigWrapper>(bodyJson, null);
                    if (wrap != null && wrap.Config != null) cfg = wrap.Config;
                }
                cfg = Normalize(cfg);
                string verr;
                if (!Validate(cfg, out verr))
                    return KqCommon.Err(400, "41007", "格式配置无效：" + verr);
                var json = KqCommon.Json(cfg);
                if (json.Length > 500)
                    return KqCommon.Err(400, "41007", "格式配置内容过长，请缩短自定义分隔符或格式串");

                var n = db.Exec("UPDATE dbo.BS_SysConfig SET Config_Value=@v, Update_Time=GETDATE() WHERE Config_Key=@k",
                    SqlSession.P("@v", json), SqlSession.P("@k", ConfigKey));
                if (n == 0)
                {
                    db.Exec("INSERT INTO dbo.BS_SysConfig(Config_Key, Config_Value, Remark, Update_Time) VALUES(@k, @v, @r, GETDATE())",
                        SqlSession.P("@k", ConfigKey), SqlSession.P("@v", json), SqlSession.P("@r", "考勤文件导入默认格式（JSON）"));
                }
                Att.Audit(db, userNo, "data", "import-format-save", "BS_SysConfig", ConfigKey, null, json, "保存文件导入默认格式");
                return AttResult.Success(new { config = cfg, saved = true, summary = Summary(cfg) });
            }
        }

        public static FormatConfig FromJobDetail(Dictionary<string, object> detail, SqlSession db)
        {
            if (detail != null && detail.ContainsKey("format") && detail["format"] != null)
            {
                string raw;
                if (detail["format"] is System.Text.Json.JsonElement je) raw = je.GetRawText();
                else
                {
                    try { raw = KqCommon.Json(detail["format"]); } catch { raw = Att.Trim(detail["format"]); }
                }
                var cfg = KqCommon.JsonParse<FormatConfig>(raw, null);
                if (cfg != null)
                {
                    cfg = Normalize(cfg);
                    string err;
                    if (Validate(cfg, out err)) return cfg;
                }
            }
            bool saved;
            return LoadSavedOrDefault(db, out saved);
        }
    }
}

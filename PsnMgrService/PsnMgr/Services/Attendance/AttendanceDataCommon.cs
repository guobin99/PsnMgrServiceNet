using PsnMgr.Bs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PsnMgrService.Services.Attendance
{
    /// <summary>
    /// 考勤数据/统计报表共享基础工具：账套校验、数据权限、参数、CSV、文件目录、哈希与作业标识。
    /// 兼容 SQL Server compatibility_level=90（不使用 OFFSET/FETCH、STRING_AGG、TRY_CAST）。
    /// </summary>
    public static class KqCommon
    {
        public const string KqReportSchemaVersion = "kq-report-1.0";

        public static AttResult Err(int status, string code, string message, object data = null)
            => AttResult.Fail(status, code, message, data);

        public static SqlSession OpenDb() => SqlAccess.Open();

        /// <summary>校验 X-KQ-Account：缺失/不存在 41001，历史写 41002（reports 模块传 40930/40932）。</summary>
        public static AttResult RequireAccount(SqlSession db, string headerCode, bool write, out AttAccountCtx ctx,
            string missingCode = "41001", string historyCode = "41002")
        {
            ctx = null;
            var code = (headerCode ?? string.Empty).Trim();
            if (code.Length == 0)
                return Err(409, missingCode, "请先选择账套后再进入考勤管理");
            var row = db.QueryRows(@"SELECT ID_KEY, Account_Code, Account_Name, CONVERT(varchar(10), Date_Bgn, 23) AS Date_Bgn,
       CONVERT(varchar(10), Date_End, 23) AS Date_End, Account_Flag FROM dbo.KQ_Account WHERE Account_Code=@c",
                SqlSession.P("@c", code)).FirstOrDefault();
            if (row == null)
                return Err(409, missingCode, "账套[" + code + "]不存在，请重新选择账套");
            ctx = new AttAccountCtx
            {
                IdKey = Att.Int(row["ID_KEY"]),
                AccountCode = Att.Trim(row["Account_Code"]),
                AccountName = Att.Trim(row["Account_Name"]),
                DateBgn = Att.Trim(row["Date_Bgn"]),
                DateEnd = Att.Trim(row["Date_End"]),
                AccountFlag = Att.Int(row["Account_Flag"])
            };
            if (write && ctx.AccountFlag != 0)
                return Err(409, historyCode, "账套[" + ctx.AccountCode + "]" + Att.FlagText(ctx.AccountFlag) + "，仅允许只读查看");
            return null;
        }

        public static string Suffix(AttAccountCtx ctx) => ctx != null && ctx.AccountFlag != 0 ? "History" : "";

        public static string Param(SqlSession db, string code, string fallback)
        {
            try
            {
                var v = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.KQ_SysParam WHERE Param_Code=@c", SqlSession.P("@c", code));
                var s = Att.Trim(v);
                return s.Length == 0 ? fallback : s;
            }
            catch { return fallback; }
        }

        public static int ParamInt(SqlSession db, string code, int fallback)
        {
            var s = Param(db, code, null);
            return int.TryParse(s, out var v) ? v : fallback;
        }

        public static double ParamDouble(SqlSession db, string code, double fallback)
        {
            var s = Param(db, code, null);
            return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        public static string ConfigStr(SqlSession db, string key, string fallback) => Att.Config(db, key, fallback);
        public static int ConfigInt(SqlSession db, string key, int fallback) => Att.ConfigInt(db, key, fallback);

        public static string FlagLabel(object flagValue)
        {
            var f = Att.Int(flagValue, -1);
            if (f == 0) return "未识别";
            if (f == 21) return "外进";
            if (f == 22) return "外出";
            if (f >= 10 && f < 20) return "刷卡";
            return "其它";
        }

        public static string JobStatusText(int status)
        {
            switch (status)
            {
                case 0: return "排队中";
                case 1: return "执行中";
                case 2: return "成功";
                case 3: return "部分失败";
                case 4: return "失败";
                case 5: return "已取消";
                default: return "未知";
            }
        }

        /// <summary>统一作业 ID："dl-12"（导入/整理）、"calc-34"（日报重算）、"rpt-56"（报表导出/月报/年报）。
        /// 分隔符用 '-' 而非 ':'：.NET Framework/IIS 的 Request.Path 校验会拒绝含冒号的 URL 路径
        /// （“从客户端(:)中检测到有潜在危险的 Request.Path 值”），导致作业轮询/取消/下载全部 500。</summary>
        public static string MakeJobId(string prefix, long id) => prefix + "-" + id.ToString(CultureInfo.InvariantCulture);

        public static bool TryParseJobId(string jobId, out string prefix, out long id)
        {
            prefix = null; id = 0;
            var s = (jobId ?? string.Empty).Trim();
            if (s.Length == 0) return false;
            // 兼容旧格式 "rpt:15" 与新格式 "rpt-15"
            var idx = s.IndexOfAny(new[] { ':', '-' });
            if (idx > 0)
            {
                prefix = s.Substring(0, idx).Trim().ToLowerInvariant();
                return long.TryParse(s.Substring(idx + 1), out id);
            }
            if (long.TryParse(s, out id)) { prefix = "auto"; return true; }
            return false;
        }

        public static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string Json(object value) => value == null ? "{}" : JsonSerializer.Serialize(value, JsonOpts);

        public static T JsonParse<T>(string json, T fallback = default(T))
        {
            if (string.IsNullOrWhiteSpace(json)) return fallback;
            try { return JsonSerializer.Deserialize<T>(json, JsonOpts) ?? fallback; }
            catch { return fallback; }
        }

        /// <summary>读取全部部门并展开子树；再与 ST_DeptRight 数据权限求交集。返回 null 表示不限制部门。</summary>
        public static List<int> ResolveDeptFilter(SqlSession db, string userNo, int? deptId, List<int> deptIds,
            out HashSet<int> allowed, out bool unrestricted, out bool scopeFiltered)
        {
            allowed = Att.AllowedDeptIds(db, userNo, out unrestricted);
            scopeFiltered = !unrestricted;
            List<int> requested = null;
            var allReq = new List<int>();
            if (deptId.HasValue && deptId.Value > 0) allReq.Add(deptId.Value);
            if (deptIds != null) allReq.AddRange(deptIds.Where(x => x > 0));
            if (allReq.Count > 0)
            {
                requested = Att.DeptSubtreeSet(db, allReq.Distinct()).ToList();
            }

            var allowedLocal = allowed;
            List<int> result;
            if (requested != null)
            {
                result = unrestricted ? requested : requested.Where(id => allowedLocal.Contains(id)).ToList();
            }
            else if (!unrestricted)
            {
                result = allowed.ToList();
            }
            else
            {
                result = null;
            }
            return result;
        }

        /// <summary>构造 p/dept 别名的部门范围 SQL 片段（int 常量内联，无注入风险）。unmatchedAllowed=true 时未匹配人员行对无限制用户保留。</summary>
        public static string DeptPredicate(List<int> deptFilter, bool unrestricted, string deptCol, bool includeUnmatchedWhenUnrestricted)
        {
            if (deptFilter == null) return "";
            if (deptFilter.Count == 0) return " AND 1=0 ";
            var sql = " AND " + deptCol + " IN (" + string.Join(",", deptFilter.Distinct()) + ")";
            if (unrestricted && includeUnmatchedWhenUnrestricted) sql = " AND (" + deptCol + " IN (" + string.Join(",", deptFilter.Distinct()) + ") OR " + deptCol + " IS NULL)";
            return sql;
        }

        public static string IntListPredicate(IEnumerable<int> ids, string col)
        {
            var list = (ids ?? Enumerable.Empty<int>()).Where(x => x > 0).Distinct().Take(10000).ToList();
            if (list.Count == 0) return null;
            return col + " IN (" + string.Join(",", list) + ")";
        }

        /// <summary>解析逗号分隔整数列表，非法项忽略。</summary>
        public static List<int> ParseIntList(string text)
        {
            var result = new List<int>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (var part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(part.Trim(), out var v) && v > 0 && !result.Contains(v)) result.Add(v);
            return result;
        }

        /// <summary>解析逗号分隔字符串列表（去空白、去空项）。</summary>
        public static List<string> ParseStrList(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new List<string>();
            return text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
        }

        /// <summary>日期区间校验（格式、先后、最大跨度）。</summary>
        public static bool CheckDateRange(string bgnText, string endText, int maxDays, out DateTime bgn, out DateTime end, out string error)
        {
            bgn = DateTime.MinValue; end = DateTime.MinValue; error = null;
            if (!Att.IsDate(bgnText, out bgn) || !Att.IsDate(endText, out end))
            { error = "日期格式须为 yyyy-MM-dd，且起止日期不能为空"; return false; }
            if (end < bgn) { error = "结束日期不能早于开始日期"; return false; }
            var days = (end - bgn).Days + 1;
            if (maxDays > 0 && days > maxDays)
            { error = "日期跨度不能超过 " + maxDays + " 天（当前 " + days + " 天）"; return false; }
            return true;
        }

        public static DateTime ClampDate(DateTime value, DateTime bgn, DateTime end)
        {
            if (value < bgn) return bgn;
            if (value > end) return end;
            return value;
        }

        /// <summary>时时刻严格 HH:mm 校验（00:00–23:59，不接受 24:00 或秒）。</summary>
        public static bool IsStrictHm(string text)
        {
            var s = (text ?? string.Empty).Trim();
            if (s.Length != 5 || s[2] != ':') return false;
            if (!int.TryParse(s.Substring(0, 2), out var h) || !int.TryParse(s.Substring(3, 2), out var m)) return false;
            return h >= 0 && h <= 23 && m >= 0 && m <= 59;
        }

        public static string FileRoot(string subDir = null)
        {
            var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "kq-files");
            if (!string.IsNullOrWhiteSpace(subDir)) root = Path.Combine(root, subDir);
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);
            return Path.GetFullPath(root);
        }

        public static string SafeFilePath(string fileName, string subDir = null)
        {
            var name = Path.GetFileName(fileName ?? string.Empty);
            if (name.Length == 0 || name.Contains("..")) return null;
            return Path.Combine(FileRoot(subDir), name);
        }

        public static AttResult ReadFileResult(string path, string downloadName, string contentType)
        {
            if (string.IsNullOrWhiteSpace(path)) return Err(410, "41009", "文件不存在或已过期清理");
            var full = Path.GetFullPath(path);
            var root = FileRoot();
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Err(403, "40301", "非法文件路径");
            if (!File.Exists(full)) return Err(410, "41009", "文件不存在或已被清理");
            var bytes = File.ReadAllBytes(full);
            var name = string.IsNullOrWhiteSpace(downloadName) ? Path.GetFileName(full) : downloadName;
            return AttResult.File(bytes, name, contentType ?? "application/octet-stream");
        }

        public static byte[] CsvBytes(IList<string> headers, IEnumerable<IList<string>> rows)
        {
            var sb = new StringBuilder();
            if (headers != null) sb.AppendLine(string.Join(",", headers.Select(CsvEscape)));
            if (rows != null)
            {
                foreach (var row in rows)
                    sb.AppendLine(string.Join(",", (row ?? new List<string>()).Select(CsvEscape)));
            }
            var body = Encoding.UTF8.GetBytes(sb.ToString());
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            var result = new byte[bom.Length + body.Length];
            Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
            Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
            return result;
        }

        public static string CsvEscape(string value)
        {
            var s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0) return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private static int _providerRegistered;

        private static void EnsureEncodingProvider()
        {
            if (_providerRegistered == 1) return;
            try
            {
                var t = Type.GetType("System.Text.CodePagesEncodingProvider, System.Text.Encoding.CodePages");
                if (t != null && Activator.CreateInstance(t) is EncodingProvider provider)
                    Encoding.RegisterProvider(provider);
            }
            catch { }
            _providerRegistered = 1;
        }

        /// <summary>按 BOM 判定编码；无 BOM 先严格 UTF-8，失败回退 GBK。</summary>
        public static string DecodeText(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            EnsureEncodingProvider();
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            try
            {
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(bytes);
            }
            catch
            {
                try { return Encoding.GetEncoding(936).GetString(bytes); }
                catch { return Encoding.UTF8.GetString(bytes); }
            }
        }

        /// <summary>CSV/TXT 解析（支持双引号转义、CRLF/LF），按首个非空行判定逗号或制表符分隔。</summary>
        public static List<List<string>> ParseDelimited(string text)
        {
            var result = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return result;
            char sep = ',';
            var firstLine = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
            if (firstLine.IndexOf(',') < 0 && firstLine.IndexOf('\t') >= 0) sep = '\t';

            var row = new List<string>();
            var field = new StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(ch);
                }
                else
                {
                    if (ch == '"') inQuotes = true;
                    else if (ch == sep) { row.Add(field.ToString()); field.Length = 0; }
                    else if (ch == '\r') { }
                    else if (ch == '\n')
                    {
                        row.Add(field.ToString()); field.Length = 0;
                        if (row.Any(c => c.Trim().Length > 0)) result.Add(row);
                        row = new List<string>();
                    }
                    else field.Append(ch);
                }
            }
            if (field.Length > 0 || row.Count > 0)
            {
                row.Add(field.ToString());
                if (row.Any(c => c.Trim().Length > 0)) result.Add(row);
            }
            return result;
        }

        public static string TrimTo(string value, int maxChars)
        {
            var s = value ?? string.Empty;
            return s.Length <= maxChars ? s : s.Substring(0, maxChars);
        }

        public static double Dbl(object value)
        {
            if (value == null || value == DBNull.Value) return 0;
            double d;
            if (double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out d)) return d;
            return 0;
        }

        public static string Num(double value, int decimals = 2) => FormatNum(value, decimals);

        public static string FormatNum(double value, int decimals = 2)
        {
            return Math.Round(value, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        public static string CheckSumRows(IEnumerable<string> canonicalLines)
        {
            var text = string.Join("\n", (canonicalLines ?? Enumerable.Empty<string>()).OrderBy(x => x, StringComparer.Ordinal));
            return Sha256Hex(text);
        }
    }
}

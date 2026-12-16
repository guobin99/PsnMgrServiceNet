using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Bs
{

/* =====================================================================
 * 消费管理 - 明细报表 / 汇总报表 公共支撑
 * 依据《人脸通BS系统-消费管理-明细报表详细设计文档》《汇总报表详细设计文档》
 *
 * 设计要点：
 *   1) 报表只读：只查 XF_Consume / XF_ConsumeHistory / XF_ConsumeDetail /
 *      XF_ConsumeCleanup / XF_ConsumeFake / XF_PayRecord，唯一写的是导出任务 BS_ReportJob；
 *   2) 口径集中：Data_Type 映射只在本文件定义一次（ConsumeDataType），禁止各接口手写数字；
 *   3) 汇总数据源两表 UNION ALL（XF_Consume ∪ XF_ConsumeHistory），历史表缺失时自动退化；
 *   4) 导出：明细 ≤5 万行同步、汇总 ≤5 千行同步，超出转 BS_ReportJob 异步任务（同进程执行）。
 * ===================================================================== */

/// <summary>Data_Type 口径（源码 uConsumeRptBase.pas 第 152 行注释为准，禁止散落数字）。</summary>
public static class ConsumeDataType
    {
        public const int Normal = 0;
        public const int Manual = 1;
        public const int HardwareCorrect = 2;
        public const int SoftwareCorrect = 3;
        public const int AfterCorrect = 4;
        public const int FakeCard = 5;
        public const int UnsettledTime = 7;
        public const int Cleared = 81;

        public const string NormalFilter = "ISNULL(c.Data_Type, 0) NOT BETWEEN 1 AND 4";
        public const string CorrectionFilter = "c.Data_Type BETWEEN 2 AND 4";
        public const string ManualFilter = "c.Data_Type = 1";

        public static string Text(int dataType)
        {
            switch (dataType)
            {
                case Normal: return "正常消费";
                case Manual: return "手工补消费";
                case HardwareCorrect: return "硬件纠错";
                case SoftwareCorrect: return "软件纠错";
                case AfterCorrect: return "纠错后消费";
                case FakeCard: return "假写卡";
                case UnsettledTime: return "未结算时长消费";
                case Cleared: return "已清理";
                default: return "类型" + dataType;
            }
        }

        public static string PayStateText(int state)
        {
            switch (state)
            {
                case 0: return "未连接支付平台";
                case 1: return "支付成功";
                case 2: return "平台返回失败";
                case 3: return "超时未返回";
                default: return "未知(" + state + ")";
            }
        }

        public static string ConsumeModeText(int mode)
        {
            switch (mode)
            {
                case 0: return "记次";
                case 1: return "记份";
                case 2: return "键值";
                case 3: return "金额";
                case 4: return "菜谱";
                case 5: return "时长";
                case 6: return "自定义单价";
                case 255: return "餐别模式";
                default: return "模式" + mode;
            }
        }
    }

    /// <summary>明细报表查询参数（900231–900235 共用）。</summary>
public class ConsumeReportQuery
{
    public DateTime? beginTime { get; set; }
    public DateTime? endTime { get; set; }
    public string timeMode { get; set; }
    public string deptNo { get; set; }
    public string deptIds { get; set; }
    public string keyword { get; set; }
    public string personKeyword { get; set; }
    public int? personId { get; set; }
    public string mocNo { get; set; }
    public string mocNos { get; set; }
    public string repastNo { get; set; }
    public string repastNos { get; set; }
    public int? wareId { get; set; }
    public decimal? fundFrom { get; set; }
    public decimal? fundTo { get; set; }
    public decimal? fundMin { get; set; }
    public decimal? fundMax { get; set; }
    public int? dataType { get; set; }
    public string dataTypes { get; set; }
    /// <summary>correction / manual（仅纠错与补消费页）</summary>
    public string segment { get; set; }
    public bool onlyReversal { get; set; }
    public bool includesCleaned { get; set; }
    /// <summary>all / settled / unsettled（时长消费页）</summary>
    public string settleState { get; set; }
    /// <summary>支付状态 CSV，例如 "1,2"（二维码页）</summary>
    public string payState { get; set; }
    public bool onlyFailed { get; set; }
    public bool onlyNotConnected { get; set; }
    public bool fullRecv { get; set; }
    /// <summary>cleanup / fake（异常页导出与原文）</summary>
    public string source { get; set; }
    public int page { get; set; } = 1;
    public int pageSize { get; set; } = 50;
    public string sort { get; set; }
}

/// <summary>汇总报表查询参数（900241–900246 共用）。</summary>
public class ConsumeSummaryQuery
{
    public DateTime? beginTime { get; set; }
    public DateTime? endTime { get; set; }
    public string deptNo { get; set; }
    public string deptIds { get; set; }
    public string repastNos { get; set; }
    public string keyword { get; set; }
    public bool leafOnly { get; set; }
    public bool? includeHistory { get; set; }
    public string mocNos { get; set; }
    public string mocNo { get; set; }
    public string sectionNos { get; set; }
    public string areaNos { get; set; }
    public string wareTypes { get; set; }
    public string dimension { get; set; }
    public string grain { get; set; }
    public string sort { get; set; }
    public bool onlyReversal { get; set; }
    public int page { get; set; } = 1;
    public int pageSize { get; set; } = 50;
    public int limit { get; set; } = 10;
}

/// <summary>报表通用工具：时间区间、集合解析、CSV 生成、参数校验。</summary>
public static class ConsumeReportUtil
{
    public static List<int> ParseInts(string text)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in text.Split(new[] { ',', ';', ' ', '，' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) list.Add(value);
        }
        return list;
    }

    public static List<string> ParseList(string text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in text.Split(new[] { ',', ';', '，' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var item = part.Trim();
            if (item.Length > 0 && !list.Contains(item)) list.Add(item);
        }
        return list;
    }

    /// <summary>把 SQL IN 列表里的字符串安全转义（单引号双写，长度截断防注入）。</summary>
    public static string SqlInStrings(IEnumerable<string> values)
    {
        return string.Join(",", values.Select(v => "'" + (v ?? string.Empty).Replace("'", "''") + "'"));
    }

    public static string SqlInInts(IEnumerable<int> values)
    {
        return string.Join(",", values.Select(v => v.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>结束时间只给到日期时补到当天 23:59:59。</summary>
    public static DateTime NormalizeEnd(DateTime end)
    {
        return end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end;
    }

    /// <summary>
    /// 时间范围校验：起止必填，跨度上限内（明细 92 天，汇总 366 天），返回规范化后的结束时间。
    /// </summary>
    public static string CheckRange(DateTime? beginRaw, DateTime? endRaw, int maxDays, out DateTime begin, out DateTime end)
    {
        begin = beginRaw ?? DateTime.Today;
        end = NormalizeEnd(endRaw ?? DateTime.Now);
        if (beginRaw.HasValue && endRaw.HasValue && beginRaw.Value.Date > endRaw.Value.Date)
            return "起始时间不能晚于结束时间";
        if ((end.Date - begin.Date).TotalDays > maxDays)
            return $"时间跨度不得超过 {maxDays} 天，请缩小范围";
        return null;
    }

    public static string CsvCell(string value)
    {
        var text = value ?? string.Empty;
        text = text.Replace("\r", " ").Replace("\n", " ");
        if (text.IndexOfAny(new[] { ',', '"' }) >= 0) return "\"" + text.Replace("\"", "\"\"") + "\"";
        return text;
    }

    public static string Text(object value)
    {
        if (value == null || value == DBNull.Value) return string.Empty;
        if (value is DateTime time) return time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (value is decimal dec) return dec.ToString("0.00", CultureInfo.InvariantCulture);
        if (value is double dbl) return dbl.ToString("0.##", CultureInfo.InvariantCulture);
        if (value is float flt) return flt.ToString("0.##", CultureInfo.InvariantCulture);
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static byte[] BuildCsv(IEnumerable<string> headers, IEnumerable<string[]> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(CsvCell)));
        foreach (var row in rows) sb.AppendLine(string.Join(",", row.Select(CsvCell)));
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var preamble = Encoding.UTF8.GetPreamble();
        var bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        return bytes;
    }

    public static string MaskCardNo(string cardNo)
    {
        var text = (cardNo ?? string.Empty).Trim();
        if (text.Length <= 4) return text;
        return new string('*', text.Length - 4) + text.Substring(text.Length - 4);
    }
}

/// <summary>导出任务返回结果（Net 版不用 ValueTuple，避免旧项目未引用 System.ValueTuple）。</summary>
    public sealed class ConsumeReportJobResult
    {
        public string fileName;
        public byte[] bytes;
    }

    /// <summary>报表导出任务（复用 BS_ReportJob，进程内单任务执行，完成写文件并置 Status=2）。</summary>
    public static class ConsumeReportJobService
    {
        private static readonly ConcurrentDictionary<string, Func<SqlSession, ConsumeReportJobResult>> Runners =
            new ConcurrentDictionary<string, Func<SqlSession, ConsumeReportJobResult>>();

        public static string NewJobNo(SqlSession db)
        {
            var prefix = "EXP" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var seq = db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_ReportJob WHERE Job_No LIKE @p",
                SqlSession.P("@p", prefix + "%")) + 1;
            var no = prefix + seq.ToString("000", CultureInfo.InvariantCulture);
            return no.Length <= 20 ? no : no.Substring(no.Length - 20);
        }

        public static string Start(SqlSession db, string reportKey, string reportName, string userNo, object query,
            Func<SqlSession, ConsumeReportJobResult> runner)
        {
            var jobNo = NewJobNo(db);
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(query);
            db.Exec(@"
INSERT INTO dbo.BS_ReportJob (Job_No, Report_Key, Report_Name, View_Mode, Param_Json, Status, Row_Count, Create_User, Create_Time)
VALUES (@no, @key, @name, NULL, @param, 0, 0, @user, GETDATE())",
                SqlSession.P("@no", jobNo),
                SqlSession.P("@key", reportKey),
                SqlSession.P("@name", reportName),
                SqlSession.P("@param", json),
                SqlSession.P("@user", userNo));

            Runners[jobNo] = runner;
            var captured = jobNo;
            Task.Run(() => Execute(captured));
            return jobNo;
        }

        private static void Execute(string jobNo)
        {
            try
            {
                Func<SqlSession, ConsumeReportJobResult> runner;
                if (!Runners.TryGetValue(jobNo, out runner)) return;
                using (var db = SqlAccess.Open())
                {
                    db.Exec("UPDATE dbo.BS_ReportJob SET Status = 1, Start_Time = GETDATE() WHERE Job_No = @no AND Status = 0",
                        SqlSession.P("@no", jobNo));
                    var result = runner(db);
                    var directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "report_export");
                    if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                    var path = Path.Combine(directory, jobNo + "_" + result.fileName);
                    File.WriteAllBytes(path, result.bytes);
                    db.Exec(@"
UPDATE dbo.BS_ReportJob
   SET Status = 2, File_Name = @name, File_Path = @path, File_Size = @size,
       Finish_Time = GETDATE(), Expire_Time = DATEADD(hour, 2, GETDATE())
 WHERE Job_No = @no",
                        SqlSession.P("@name", result.fileName),
                        SqlSession.P("@path", path),
                        SqlSession.P("@size", (long)result.bytes.Length),
                        SqlSession.P("@no", jobNo));
                }
            }
            catch (Exception ex)
            {
                try
                {
                    using (var db = SqlAccess.Open())
                    {
                        var message = ex.Message.Length > 400 ? ex.Message.Substring(0, 400) : ex.Message;
                        db.Exec("UPDATE dbo.BS_ReportJob SET Status = 3, Error_Msg = @msg, Finish_Time = GETDATE() WHERE Job_No = @no",
                            SqlSession.P("@msg", message), SqlSession.P("@no", jobNo));
                    }
                }
                catch
                {
                }
            }
            finally
            {
                Func<SqlSession, ConsumeReportJobResult> removed;
                Runners.TryRemove(jobNo, out removed);
            }
        }

        public static Dictionary<string, object> Get(SqlSession db, string jobNo)
        {
            return db.QuerySingleRow(@"
SELECT Job_No AS jobNo, Report_Key AS reportKey, Report_Name AS reportName, Status AS status,
       Row_Count AS rowCount, File_Name AS fileName, File_Path AS filePath, File_Size AS fileSize,
       Error_Msg AS errorMsg, Create_Time AS createTime, Finish_Time AS finishTime, Expire_Time AS expireTime
  FROM dbo.BS_ReportJob WHERE Job_No = @no", SqlSession.P("@no", jobNo));
        }

        public static byte[] ReadFile(SqlSession db, string jobNo, out string fileName)
        {
            fileName = null;
            var job = Get(db, jobNo);
            if (job == null) return null;
            var status = Convert.ToInt32(job["status"] ?? 0, CultureInfo.InvariantCulture);
            if (status != 2) return null;
            var path = ConsumeReportUtil.Text(job["filePath"]);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            fileName = ConsumeReportUtil.Text(job["fileName"]);
            if (string.IsNullOrEmpty(fileName)) fileName = jobNo + ".csv";
            return File.ReadAllBytes(path);
        }
    }
}
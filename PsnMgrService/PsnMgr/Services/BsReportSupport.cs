using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace PsnMgr.Bs
{
    /* ============================================================================
     * 卡务中心 - 结算与报表 支撑层（与 NetCore 版同名同签名，便于两端逻辑对齐）
     *  - 报表统一返回「列定义 + 数据行 + 合计 + 分页」，前端按列定义渲染
     *  - 报表只读，不改任何 CS 表；统计优先调用 CS 存储过程
     *  - 导出为 xlsx（自研最小写入器，不引入第三方包）
     * ==========================================================================*/

    /// <summary>报表列定义：key 与数据行字典键一致，type 供前端选择渲染方式。</summary>
    public sealed class ReportColumn
    {
        public string key { get; set; }
        public string title { get; set; }
        public string type { get; set; }
        public int width { get; set; }
        public bool sum { get; set; }

        public ReportColumn()
        {
            key = string.Empty;
            title = string.Empty;
            type = "string";
            width = 120;
        }

        public static ReportColumn Of(string key, string title, string type = "string", int width = 120, bool sum = false)
        {
            return new ReportColumn { key = key, title = title, type = type, width = width, sum = sum };
        }
    }

    /// <summary>分页信息，前端原样使用。</summary>
    public sealed class ReportPaging
    {
        public int page { get; set; }
        public int pageSize { get; set; }
        public int total { get; set; }
    }

    /// <summary>报表三段结构。</summary>
    public sealed class ReportResult
    {
        public List<ReportColumn> columns { get; set; }
        public List<Dictionary<string, object>> rows { get; set; }
        public Dictionary<string, object> summary { get; set; }
        public ReportPaging paging { get; set; }

        public ReportResult()
        {
            columns = new List<ReportColumn>();
            rows = new List<Dictionary<string, object>>();
            summary = new Dictionary<string, object>();
            paging = new ReportPaging();
        }
    }

    public static class ReportText
    {
        public static string Money(decimal? value)
        {
            return (value ?? 0m).ToString("0.00", CultureInfo.InvariantCulture);
        }

        public static string Int(int? value)
        {
            return (value ?? 0).ToString(CultureInfo.InvariantCulture);
        }

        public static string Date(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty;
        }

        public static string Time(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : string.Empty;
        }

        /// <summary>证件号掩码：前 6 后 4，长度不足时全部星号，避免泄露。</summary>
        public static string MaskCert(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var text = value.Trim();
            if (text.Length <= 10) return new string('*', text.Length);
            return text.Substring(0, 6) + new string('*', Math.Max(4, text.Length - 10)) + text.Substring(text.Length - 4);
        }
    }

    /// <summary>报表区间：左闭右开，起止按天解释。</summary>
    public static class ReportRange
    {
        public static string Normalize(DateTime? from, DateTime? to, int maxDays, out DateTime start, out DateTime endExclusive)
        {
            start = (from ?? DateTime.Today).Date;
            var endDay = (to ?? start).Date;
            endExclusive = endDay.AddDays(1);
            if (endDay < start) return "结束日期不能早于开始日期";
            if (maxDays > 0 && (endExclusive - start).TotalDays > maxDays)
                return string.Format("查询时间跨度不能超过 {0} 天", maxDays);
            return null;
        }
    }

    /// <summary>
    /// 部门数据权限：管理员不受限；其他操作员取 ST_DeptRight.Check_State = 0 的部门，
    /// 与请求显式选择的部门取交集。无授权时返回空结果而不是全部数据。
    /// </summary>
    public sealed class ReportScope
    {
        public bool All { get; set; }
        public List<string> DeptNos { get; set; }

        public ReportScope()
        {
            DeptNos = new List<string>();
        }

        public bool Empty
        {
            get { return !All && DeptNos.Count == 0; }
        }

        /// <summary>生成 " AND alias.Dept_No IN (...)"；无权限时追加 1 = 0。</summary>
        public string Filter(string alias, List<SqlParameter> parameters)
        {
            if (All) return string.Empty;
            if (DeptNos.Count == 0) return " AND 1 = 0";
            var names = new List<string>();
            for (var i = 0; i < DeptNos.Count; i++)
            {
                var name = "@rscope" + i;
                names.Add(name);
                parameters.Add(SqlSession.P(name, DeptNos[i]));
            }
            return " AND " + alias + ".Dept_No IN (" + string.Join(",", names) + ")";
        }

        public static ReportScope Load(SqlSession db, string userNo, string deptNosText)
        {
            var requested = (deptNosText ?? string.Empty)
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var all = false;
            if (!string.IsNullOrWhiteSpace(userNo))
            {
                var roleValue = db.Scalar(
                    "SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u AND ISNULL(Is_Del, 0) = 0",
                    SqlSession.P("@u", userNo));
                var role = roleValue == null ? null : roleValue.ToString();
                all = string.Equals(role, "Administrators", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase);
            }

            if (all)
            {
                // 管理员：未指定部门即全量
                return new ReportScope { All = requested.Count == 0, DeptNos = requested };
            }

            if (string.IsNullOrWhiteSpace(userNo)) return new ReportScope();

            var allowed = db.Query<DeptNoRow>(
                @"SELECT DISTINCT D.Dept_No AS Dept_No
                    FROM dbo.ST_DeptRight R
                    JOIN dbo.ST_Department D ON D.Dept_ID = R.Dept_ID
                   WHERE R.User_No = @u AND ISNULL(R.Check_State, 0) = 0",
                SqlSession.P("@u", userNo))
                .Select(r => (r.Dept_No ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .ToList();

            if (requested.Count > 0)
                allowed = allowed.Where(d => requested.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();

            return new ReportScope { DeptNos = allowed.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        }
    }

    public sealed class DeptNoRow
    {
        public string Dept_No { get; set; }
    }

    /* ---------------- CS 存储过程返回行（列名与数据库一致，便于自动绑定） ---------------- */

    public sealed class AccountRepRow
    {
        public int Card_Count { get; set; }
        public int Supply_Count { get; set; }
        public int Subsidy_Count { get; set; }
        public int Alter_Count { get; set; }
        public int Take_Count { get; set; }
        public int Back_Count { get; set; }
        public int Transfer_Count { get; set; }
        public int Change_Count { get; set; }
        public decimal Card_Charge { get; set; }
        public decimal Card_Foregif { get; set; }
        public decimal Supply_Fund { get; set; }
        public decimal Subsidy_Fund { get; set; }
        public decimal Small_Fund { get; set; }
        public decimal Alter_Fee { get; set; }
        public decimal Take_Fund { get; set; }
        public decimal Back_Fund { get; set; }
        public decimal Back_Foregift { get; set; }
        public decimal Transfer_Fund { get; set; }
        public int Count { get; set; }
        public decimal Mny_Sum { get; set; }
        public string Date_Bgn { get; set; }
        public string Date_End { get; set; }
        public string User_Name { get; set; }
        public int AllConsumeCount { get; set; }
        public decimal AllConsumeMoney { get; set; }
    }

    public sealed class ForegiftRow
    {
        public string Type_No { get; set; }
        public string Type_Name { get; set; }
        public decimal Card_Foregift { get; set; }
        public decimal Card_Charge { get; set; }
        public decimal Alter_Fee { get; set; }
    }

    public sealed class CardStatusRepRow
    {
        public string Select_Dept { get; set; }
        public DateTime? Date_Bgn { get; set; }
        public DateTime? Date_End { get; set; }
        public string Dept_Name { get; set; }
        public int Card_Count { get; set; }
        public int Using_Count { get; set; }
        public int Loss_Count { get; set; }
        public int Logout_Count { get; set; }
    }

    public sealed class PersonalRepRow
    {
        public string Person_No { get; set; }
        public string Person_Name { get; set; }
        public string Dept_No { get; set; }
        public string Dept_Name { get; set; }
        public decimal Card_Balance { get; set; }
        public string Card_No { get; set; }
        public decimal Supply_Fund { get; set; }
        public decimal ConSume_Fund { get; set; }
        public decimal Subsidy_Fund { get; set; }
        public decimal Take_Fund { get; set; }
        public decimal Transfer_Fund { get; set; }
        public decimal Mny_Balance { get; set; }
    }

    /* ---------------- 报表作业 ---------------- */

    public sealed class ReportJobRow
    {
        public int Job_ID { get; set; }
        public string Report_Code { get; set; }
        public string Params_Json { get; set; }
        public int Status { get; set; }
        public int Progress { get; set; }
        public string File_Path { get; set; }
        public int? Row_Count { get; set; }
        public string Message { get; set; }
        public string Create_User { get; set; }
        public DateTime? Create_Time { get; set; }
        public DateTime? Finish_Time { get; set; }
    }

    /// <summary>导出任务：小数据量同步返回，大数据量落 BS_ReportJob 并生成文件供下载。</summary>
    public static class ReportJobStore
    {
        public static string Dir
        {
            get
            {
                var path = Path.Combine(Path.GetTempPath(), "psn-reports");
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                return path;
            }
        }

        public static int Create(SqlSession db, string reportCode, string paramsJson, string userNo)
        {
            db.Exec(
                @"INSERT INTO dbo.BS_ReportJob (Report_Code, Params_Json, Status, Progress, Create_User, Create_Time)
                  VALUES (@c, @p, 1, 10, @u, GETDATE())",
                SqlSession.P("@c", reportCode), SqlSession.P("@p", paramsJson),
                SqlSession.P("@u", string.IsNullOrWhiteSpace(userNo) ? "system" : userNo));
            return Convert.ToInt32(db.Scalar("SELECT MAX(Job_ID) FROM dbo.BS_ReportJob"));
        }

        public static string Finish(SqlSession db, int jobId, byte[] content, string fileName)
        {
            var path = Path.Combine(Dir, jobId + "_" + fileName);
            File.WriteAllBytes(path, content);
            db.Exec(
                @"UPDATE dbo.BS_ReportJob SET Status = 2, Progress = 100, File_Path = @p, Row_Count = @r, Finish_Time = GETDATE()
                   WHERE Job_ID = @id",
                SqlSession.P("@p", path), SqlSession.P("@r", 0), SqlSession.P("@id", jobId));
            return path;
        }

        public static void Complete(SqlSession db, int jobId, string path, int rowCount)
        {
            db.Exec(
                @"UPDATE dbo.BS_ReportJob SET Status = 2, Progress = 100, File_Path = @p, Row_Count = @r, Finish_Time = GETDATE()
                   WHERE Job_ID = @id",
                SqlSession.P("@p", path), SqlSession.P("@r", rowCount), SqlSession.P("@id", jobId));
        }

        public static void Fail(SqlSession db, int jobId, string message)
        {
            var text = message ?? string.Empty;
            db.Exec(
                @"UPDATE dbo.BS_ReportJob SET Status = 3, Progress = 100, Message = @m, Finish_Time = GETDATE()
                   WHERE Job_ID = @id",
                SqlSession.P("@m", text.Length > 500 ? text.Substring(0, 500) : text), SqlSession.P("@id", jobId));
        }

        public static ReportJobRow Find(SqlSession db, int jobId)
        {
            return db.QuerySingle<ReportJobRow>(
                @"SELECT Job_ID, Report_Code, Params_Json, Status, Progress, File_Path, Row_Count, Message,
                         Create_User, Create_Time, Finish_Time
                    FROM dbo.BS_ReportJob WHERE Job_ID = @id", SqlSession.P("@id", jobId));
        }

        public static bool TableExists(SqlSession db)
        {
            return db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_ReportJob', 'U') IS NULL THEN 0 ELSE 1 END") == 1;
        }
    }

    /* ---------------- 最小 xlsx 写入器 ---------------- */

    /// <summary>
    /// 生成单工作表 xlsx：第 1 行标题、第 2 行查询条件、第 3 行列名、数据行、末行合计。
    /// 只用 BCL 的 ZipArchive，NetCore 与 .NET Framework 通用，不引入第三方包。
    /// </summary>
    public static class SimpleXlsx
    {
        private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        public static byte[] Build(string sheetName, string title, string conditionLine,
            IList<ReportColumn> columns, IEnumerable<Dictionary<string, object>> rows,
            Dictionary<string, object> summary)
        {
            using (var buffer = new MemoryStream())
            {
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                {
                    WriteEntry(zip, "[Content_Types].xml", ContentTypes());
                    WriteEntry(zip, "_rels/.rels", RootRels());
                    WriteEntry(zip, "xl/workbook.xml", Workbook(SafeSheetName(sheetName)));
                    WriteEntry(zip, "xl/_rels/workbook.xml.rels", WorkbookRels());
                    WriteEntry(zip, "xl/worksheets/sheet1.xml", Sheet(title, conditionLine, columns, rows, summary));
                }
                return buffer.ToArray();
            }
        }

        private static string SafeSheetName(string name)
        {
            var text = string.IsNullOrWhiteSpace(name) ? "Sheet1" : name.Trim();
            foreach (var ch in new[] { '\\', '/', '?', '*', '[', ']', ':' }) text = text.Replace(ch, '_');
            return text.Length > 31 ? text.Substring(0, 31) : text;
        }

        private static void WriteEntry(ZipArchive zip, string path, string content)
        {
            var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            using (var stream = entry.Open())
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        private static string ContentTypes()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                   "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                   "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                   "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                   "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                   "</Types>";
        }

        private static string RootRels()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                   "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                   "</Relationships>";
        }

        private static string Workbook(string sheetName)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<workbook xmlns=\"" + Ns + "\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                   "<sheets><sheet name=\"" + XmlEscape(sheetName) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>";
        }

        private static string WorkbookRels()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                   "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                   "</Relationships>";
        }

        private static string Sheet(string title, string conditionLine, IList<ReportColumn> columns,
            IEnumerable<Dictionary<string, object>> rows, Dictionary<string, object> summary)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"").Append(Ns).Append("\">");

            sb.Append("<cols>");
            for (var i = 0; i < columns.Count; i++)
            {
                var width = Math.Max(8, columns[i].width / 8.0);
                sb.Append("<col min=\"").Append(i + 1).Append("\" max=\"").Append(i + 1)
                  .Append("\" width=\"").Append(width.ToString("0.#", CultureInfo.InvariantCulture))
                  .Append("\" customWidth=\"1\"/>");
            }
            sb.Append("</cols>");

            sb.Append("<sheetData>");
            var rowIndex = 1;

            // 第 1 行标题
            sb.Append("<row r=\"").Append(rowIndex).Append("\">")
              .Append(TextCell("A" + rowIndex, title)).Append("</row>");
            rowIndex++;

            // 第 2 行查询条件
            sb.Append("<row r=\"").Append(rowIndex).Append("\">")
              .Append(TextCell("A" + rowIndex, conditionLine)).Append("</row>");
            rowIndex++;

            // 第 3 行列名
            sb.Append("<row r=\"").Append(rowIndex).Append("\">");
            for (var i = 0; i < columns.Count; i++)
                sb.Append(TextCell(CellRef(i, rowIndex), columns[i].title));
            sb.Append("</row>");
            rowIndex++;

            // 数据
            foreach (var row in rows)
            {
                sb.Append("<row r=\"").Append(rowIndex).Append("\">");
                for (var i = 0; i < columns.Count; i++)
                {
                    object value;
                    row.TryGetValue(columns[i].key, out value);
                    sb.Append(ValueCell(CellRef(i, rowIndex), value, columns[i].type));
                }
                sb.Append("</row>");
                rowIndex++;
            }

            // 合计
            if (summary != null && summary.Count > 0)
            {
                sb.Append("<row r=\"").Append(rowIndex).Append("\">");
                for (var i = 0; i < columns.Count; i++)
                {
                    if (i == 0)
                    {
                        sb.Append(TextCell(CellRef(0, rowIndex), "合计"));
                        continue;
                    }
                    object value;
                    summary.TryGetValue(columns[i].key, out value);
                    sb.Append(ValueCell(CellRef(i, rowIndex), value, columns[i].type));
                }
                sb.Append("</row>");
            }

            sb.Append("</sheetData></worksheet>");
            return sb.ToString();
        }

        private static string CellRef(int columnIndex, int rowIndex)
        {
            var name = string.Empty;
            var index = columnIndex + 1;
            while (index > 0)
            {
                var mod = (index - 1) % 26;
                name = (char)('A' + mod) + name;
                index = (index - mod) / 26;
            }
            return name + rowIndex;
        }

        private static string TextCell(string reference, string text)
        {
            return "<c r=\"" + reference + "\" t=\"inlineStr\"><is><t xml:space=\"preserve\">" +
                   XmlEscape(text ?? string.Empty) + "</t></is></c>";
        }

        private static string ValueCell(string reference, object value, string type)
        {
            if (value == null) return TextCell(reference, string.Empty);
            if (type == "money" || type == "int")
            {
                var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                decimal number;
                if (decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out number))
                {
                    var formatted = type == "int"
                        ? ((long)number).ToString(CultureInfo.InvariantCulture)
                        : number.ToString("0.00", CultureInfo.InvariantCulture);
                    return "<c r=\"" + reference + "\"><v>" + formatted + "</v></c>";
                }
            }
            return TextCell(reference, Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private static string XmlEscape(string text)
        {
            var sb = new StringBuilder(text.Length + 16);
            foreach (var ch in text)
            {
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&apos;"); break;
                    default:
                        if (ch < 0x20 && ch != '\t' && ch != '\n') sb.Append(' ');
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}

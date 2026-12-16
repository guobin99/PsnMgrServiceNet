using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace PsnMgr.Bs
{
    /* =====================================================================
     * 卡务中心-结算与报表 公共支撑（.NET Framework 版）
     * 与 NetCore 版 CardReportSupport.cs 同名同签名、同 SQL、同口径，
     * 两端共用同一个数据库与菜单权限，改动时须同步。
     *
     * 设计要点（对应设计文档章节）：
     *   1) 报表只读：全部走 SqlAccess.Open()，不改写 CS 业务表（1.2 边界）；
     *   2) 口径不重写：CS 存储过程/函数直接调用，参数顺序与 CS 相同（3.7、4.6、5.7、6.6）；
     *   3) 时间语义：BS 对外左闭右开，调 CS 闭区间过程时统一换算（ToClosedRange）；
     *   4) 列定义由服务端下发，前端按定义渲染（3.4）；
     *   5) 导出小同步大异步（3.5、11.3）；
     *   6) 数据权限取 ST_DeptRight 显式授权，为空返回 40904 而非全量（5.3、12.3）。
     *
     * 语法说明：本项目为 .NET Framework 4.8，语言级别 7.3，
     * 不使用 switch 表达式、可空引用类型、required/init 等 C# 8+ 语法。
     * ===================================================================== */

    /// <summary>报表列定义构造器：键名写死为前端约定的 camelCase（后端 JSON 保持原始名称）。</summary>
    public static class ReportCol
    {
        public static Dictionary<string, object> C(string key, string title, string type, int width, bool sum = false)
        {
            return new Dictionary<string, object>
            {
                { "key", key },
                { "title", title },
                { "type", type },
                { "width", width },
                { "sum", sum },
            };
        }
    }

    /// <summary>报表查询条件。导出任务把它序列化进 BS_ReportJob.Param_Json，异步执行时原样复现。</summary>
    public sealed class ReportQuery
    {
        public string From { get; set; }
        public string To { get; set; }
        public string DeptNos { get; set; }
        public bool IncludeDeleted { get; set; }
        public int Page { get; set; }

        public ReportQuery()
        {
            Page = 1;
            PageSize = 50;
        }

        public int PageSize { get; set; }
        public string CashierNo { get; set; }
        public bool SubsidyAsCash { get; set; }
        public string AsOf { get; set; }
        public string TypeNos { get; set; }
        /// <summary>资金明细的七类流水筛选（逗号分隔）</summary>
        public string Types { get; set; }
        public string Mode { get; set; }
        public bool Compare { get; set; }
        public string Direction { get; set; }
        public string Keyword { get; set; }
        public string ViewColumns { get; set; }
        public bool OnlyWithCard { get; set; }

        public string ToJson()
        {
            return JsonConvert.SerializeObject(this);
        }

        public static ReportQuery FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new ReportQuery();
            try
            {
                return JsonConvert.DeserializeObject<ReportQuery>(json) ?? new ReportQuery();
            }
            catch
            {
                return new ReportQuery();
            }
        }

        /// <summary>导出文件第二行：查询条件（含口径开关，避免报表被误当同一口径）。</summary>
        public string ConditionText(string basis = null)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(From)) parts.Add("区间 " + From + " ~ " + To);
            if (!string.IsNullOrWhiteSpace(AsOf)) parts.Add("截止日 " + AsOf);
            if (!string.IsNullOrWhiteSpace(CashierNo)) parts.Add("出纳员 " + CashierNo);
            if (!string.IsNullOrWhiteSpace(DeptNos)) parts.Add("部门 " + DeptNos);
            else parts.Add("部门 按数据权限");
            if (!string.IsNullOrWhiteSpace(TypeNos)) parts.Add("卡类 " + TypeNos);
            if (!string.IsNullOrWhiteSpace(Mode)) parts.Add("口径 " + (Mode == "stock" ? "按当前存量" : "按开户日期"));
            if (!string.IsNullOrWhiteSpace(Direction)) parts.Add("方向 " + Direction);
            if (!string.IsNullOrWhiteSpace(Keyword)) parts.Add("关键字 " + Keyword);
            if (SubsidyAsCash) parts.Add("补贴计入现金");
            if (IncludeDeleted) parts.Add("含注销人员");
            if (OnlyWithCard) parts.Add("仅有卡人员");
            if (!string.IsNullOrWhiteSpace(basis)) parts.Add("余额口径 " + basis);
            parts.Add("生成时间 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            return "查询条件：" + string.Join("；", parts);
        }
    }

    /// <summary>数据权限范围：显式授权部门（ST_DeptRight.Check_State = 0）与用户指定的部门前缀取交集。</summary>
    public sealed class ReportScope
    {
        public string UserNo { get; set; }
        public bool IsAdmin { get; set; }
        public List<SqlParameter> Parameters { get; set; }
        public bool HasPermission { get; set; }
        /// <summary>SQL 片段，已带前导 AND，可直接拼在 WHERE 之后。</summary>
        public string Filter { get; set; }
        public List<string> DeptPrefixes { get; set; }

        public ReportScope()
        {
            UserNo = string.Empty;
            Parameters = new List<SqlParameter>();
            Filter = " AND 1 = 1";
            DeptPrefixes = new List<string>();
            HasPermission = true;
        }

        public static ReportScope Build(SqlSession db, string userNo, string deptNos)
        {
            var parameters = new List<SqlParameter>();
            var prefixes = SplitList(deptNos);

            var roleNo = string.Empty;
            try
            {
                var raw = db.Scalar("SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u",
                    SqlSession.P("@u", userNo)) as string;
                roleNo = (raw ?? string.Empty).Trim();
            }
            catch
            {
                // ST_UserInfo 缺失或结构差异时按普通用户处理
            }

            var isAdmin = string.Equals(roleNo, "Administrators", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase);

            var builder = new StringBuilder();
            var hasPermission = true;

            if (!isAdmin)
            {
                var count = 0;
                try
                {
                    count = db.ScalarInt(
                        "SELECT COUNT(1) FROM dbo.ST_DeptRight WHERE Check_State = 0 AND User_No = @u",
                        SqlSession.P("@u", userNo));
                }
                catch
                {
                    count = 0;
                }
                // 无显式授权即无数据权限，返回空结果（比"查不到就放开"安全，也与 CS 一致）
                hasPermission = count > 0;
                parameters.Add(SqlSession.P("@scopeUser", userNo));
                builder.Append(" AND p.Dept_ID IN (SELECT r.Dept_ID FROM dbo.ST_DeptRight r WHERE r.Check_State = 0 AND r.User_No = @scopeUser)");
            }

            if (prefixes.Count > 0)
            {
                var likes = new List<string>();
                for (var i = 0; i < prefixes.Count; i++)
                {
                    var name = "@deptP" + i.ToString(CultureInfo.InvariantCulture);
                    likes.Add("d.Dept_No LIKE " + name + " + '%'");
                    parameters.Add(SqlSession.P(name, prefixes[i]));
                }
                builder.Append(" AND (").Append(string.Join(" OR ", likes)).Append(')');
            }

            var scope = new ReportScope();
            scope.UserNo = userNo;
            scope.IsAdmin = isAdmin;
            scope.Parameters = parameters;
            scope.HasPermission = hasPermission;
            scope.Filter = builder.Length == 0 ? " AND 1 = 1" : builder.ToString();
            scope.DeptPrefixes = prefixes;
            return scope;
        }

        /// <summary>含注销开关（3.2 原则五：默认排除 ST_Person.Is_Del = 1）</summary>
        public string DeletedFilter(bool includeDeleted)
        {
            return includeDeleted ? " AND 1 = 1" : " AND ISNULL(p.Is_Del, 0) = 0";
        }

        /// <summary>把人员范围固化成 #Scope，供资金明细七段投影共用（7.3）</summary>
        public List<SqlParameter> ApplyPersonScope(SqlSession db, ReportQuery query)
        {
            db.Exec("IF OBJECT_ID('tempdb..#Scope') IS NOT NULL DROP TABLE #Scope");
            var sql = new StringBuilder();
            sql.Append("SELECT p.Person_ID INTO #Scope FROM dbo.ST_Person p LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID WHERE 1 = 1");
            sql.Append(DeletedFilter(query.IncludeDeleted));
            sql.Append(Filter);
            var parameters = new List<SqlParameter>(Parameters);
            if (!string.IsNullOrWhiteSpace(query.Keyword))
            {
                sql.Append(" AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + query.Keyword.Trim() + "%"));
            }
            db.Exec(sql.ToString(), parameters.ToArray());
            return parameters;
        }

        public static List<string> SplitList(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return new List<string>();
            return value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>一张报表的查询结果（页面与导出共用同一份数据，避免两套口径）。</summary>
    public sealed class ReportPayload
    {
        public string ReportKey { get; set; }
        public string ReportName { get; set; }
        public string GeneratedAt { get; set; }
        public List<Dictionary<string, object>> Columns { get; set; }
        public List<Dictionary<string, object>> Rows { get; set; }
        public Dictionary<string, object> Summary { get; set; }
        public Dictionary<string, object> Totals { get; set; }
        public int Total { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public List<string> Notes { get; set; }
        public string Basis { get; set; }
        public string AsOf { get; set; }
        /// <summary>报表特有的附加字段（如押金卡费子表、状态合计、卡类字典）</summary>
        public Dictionary<string, object> Extra { get; set; }

        public ReportPayload()
        {
            ReportKey = string.Empty;
            ReportName = string.Empty;
            GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            Columns = new List<Dictionary<string, object>>();
            Rows = new List<Dictionary<string, object>>();
            Notes = new List<string>();
            Extra = new Dictionary<string, object>();
            Page = 1;
        }

        public ReportPayload(string key, string name) : this()
        {
            ReportKey = key;
            ReportName = name;
        }

        /// <summary>统一响应体：列定义 + 数据行 + 合计 + 分页 + 附加字段（3.4）。</summary>
        public Dictionary<string, object> ToBody()
        {
            var body = new Dictionary<string, object>();
            body["reportKey"] = ReportKey;
            body["reportName"] = ReportName;
            body["generatedAt"] = GeneratedAt;
            body["columns"] = Columns;
            body["rows"] = Rows;
            body["summary"] = Summary;
            body["totals"] = Totals;
            if (PageSize > 0)
            {
                body["paging"] = new Dictionary<string, object>
                {
                    { "page", Page },
                    { "pageSize", PageSize },
                    { "total", Total },
                };
            }
            else
            {
                body["paging"] = null;
            }
            body["notes"] = Notes;
            body["basis"] = Basis;
            body["asOf"] = AsOf;
            foreach (var item in Extra)
            {
                body[item.Key] = item.Value;
            }
            return body;
        }
    }

    /// <summary>报表口径工具：日期换算、金额格式化、合计。</summary>
    public static class ReportUtil
    {
        public const int MaxSpanDays = 366;

        public static DateTime? ParseDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            DateTime parsed;
            return DateTime.TryParse(value, out parsed) ? parsed.Date : (DateTime?)null;
        }

        public static string DateText(DateTime value)
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        public static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            return value > max ? max : value;
        }

        /// <summary>BS 对外左闭右开，调 CS 闭区间过程时换算为「终止日 + 1 天 - 1 秒」（3.7）。</summary>
        public static void ToClosedRange(DateTime from, DateTime to, out DateTime begin, out DateTime end)
        {
            begin = from.Date;
            end = to.Date.AddDays(1).AddSeconds(-1);
        }

        public static string ValidateRange(DateTime from, DateTime to)
        {
            if (to < from) return "结束日期不能早于开始日期";
            if ((to.Date - from.Date).TotalDays + 1 > MaxSpanDays)
                return "查询时间跨度不能超过 " + MaxSpanDays + " 天，请分段查询";
            return null;
        }

        public static decimal Money(object value)
        {
            if (value == null) return 0m;
            if (value is decimal) return (decimal)value;
            decimal parsed;
            return decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any,
                CultureInfo.InvariantCulture, out parsed) ? parsed : 0m;
        }

        /// <summary>小数读取：参数可能写成 0.05 或 5%，统一按小数使用。</summary>
        public static decimal Number(string text, decimal fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            var value = text.Trim();
            var percent = value.EndsWith("%", StringComparison.Ordinal);
            if (percent) value = value.TrimEnd('%').Trim();
            decimal parsed;
            if (!decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out parsed)) return fallback;
            return percent ? parsed / 100m : parsed;
        }

        public static int Int(object value)
        {
            if (value == null) return 0;
            if (value is int) return (int)value;
            int parsed;
            return int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any,
                CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        public static object Val(Dictionary<string, object> row, string key)
        {
            if (row == null) return null;
            object value;
            return row.TryGetValue(key, out value) ? value : null;
        }

        public static string Text(object value)
        {
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public static string MoneyText(object value)
        {
            return Money(value).ToString("0.00", CultureInfo.InvariantCulture);
        }

        /// <summary>合计行：只合计 sum = true 的列，与页面合计行一致。</summary>
        public static Dictionary<string, object> SumRows(List<Dictionary<string, object>> rows, IEnumerable<string> keys)
        {
            var result = new Dictionary<string, object>();
            foreach (var key in keys) result[key] = 0m;
            foreach (var row in rows)
            {
                foreach (var key in result.Keys.ToList())
                {
                    result[key] = Money(result[key]) + Money(Val(row, key));
                }
            }
            foreach (var key in result.Keys.ToList())
            {
                result[key] = decimal.Round(Money(result[key]), 2);
            }
            return result;
        }

        public static List<string> SumKeys(IEnumerable<Dictionary<string, object>> columns)
        {
            return columns.Where(column => Val(column, "sum") is bool && (bool)Val(column, "sum"))
                .Select(column => Text(Val(column, "key")))
                .ToList();
        }
    }

    /// <summary>报表数据生成：五个报表各一个入口，页面与导出共用。</summary>
    public static class CardReportBiz
    {
        /* ---------------- 依赖对象检查（11.5） ---------------- */

        public static bool ObjectExists(SqlSession db, string name, string type)
        {
            try
            {
                return db.ScalarInt("SELECT CASE WHEN OBJECT_ID(@n, @t) IS NULL THEN 0 ELSE 1 END",
                    SqlSession.P("@n", name), SqlSession.P("@t", type)) == 1;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>返回缺失的对象名；全部存在时返回 null（页面据此禁用查询并提示装脚本）。</summary>
        public static string MissingObject(SqlSession db, string reportKey)
        {
            if (reportKey == "card.report.cashier")
            {
                if (!ObjectExists(db, "dbo.st_pd_AccountRep", "P")) return "dbo.st_pd_AccountRep";
                if (!ObjectExists(db, "dbo.st_pd_CardForegiftCharge", "P")) return "dbo.st_pd_CardForegiftCharge";
            }
            else if (reportKey == "card.report.balance")
            {
                if (!ObjectExists(db, "dbo.st_fn_PersonTransStat", "IF")
                    && !ObjectExists(db, "dbo.st_fn_PersonTransStat", "TF")
                    && !ObjectExists(db, "dbo.st_fn_PersonTransStat", "FN"))
                    return "dbo.st_fn_PersonTransStat";
            }
            else if (reportKey == "card.report.cardState")
            {
                if (!ObjectExists(db, "dbo.st_pd_CardStatusRep", "P")) return "dbo.st_pd_CardStatusRep";
            }
            return null;
        }

        /* ================= 一、会计出纳报表（第四章） ================= */

        public sealed class CashierResult
        {
            public ReportPayload Income { get; set; }
            public ReportPayload Foregift { get; set; }
            public Dictionary<string, object> Cards { get; set; }
            public string From { get; set; }
            public string To { get; set; }
            public string CashierNo { get; set; }
            public string CashierName { get; set; }
            public bool SubsidyAsCash { get; set; }
            public List<Dictionary<string, object>> Raw { get; set; }
        }

        public static CashierResult Cashier(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var from = ReportUtil.ParseDate(query.From) ?? DateTime.Today;
            var to = ReportUtil.ParseDate(query.To) ?? from;
            DateTime begin, end;
            ReportUtil.ToClosedRange(from, to, out begin, out end);

            var allCashier = string.IsNullOrWhiteSpace(query.CashierNo);
            var cashierNo = allCashier ? "AllUsers" : query.CashierNo.Trim();
            var cashierName = allCashier ? "所有出纳员" : query.CashierNo.Trim();

            var raw = db.QuerySingleRow("EXEC dbo.st_pd_AccountRep @UserNo, @UserName, @DateBgn, @DateEnd",
                SqlSession.P("@UserNo", cashierNo),
                SqlSession.P("@UserName", cashierName),
                SqlSession.P("@DateBgn", begin),
                SqlSession.P("@DateEnd", end));

            var cardCount = ReportUtil.Int(ReportUtil.Val(raw, "Card_Count"));
            var cardCharge = ReportUtil.Money(ReportUtil.Val(raw, "Card_Charge"));
            var cardForegift = ReportUtil.Money(ReportUtil.Val(raw, "Card_Foregif"));
            var supplyCount = ReportUtil.Int(ReportUtil.Val(raw, "Supply_Count"));
            var supplyFund = ReportUtil.Money(ReportUtil.Val(raw, "Supply_Fund"));
            var subsidyCount = ReportUtil.Int(ReportUtil.Val(raw, "Subsidy_Count"));
            var subsidyFund = ReportUtil.Money(ReportUtil.Val(raw, "Subsidy_Fund"));
            var takeCount = ReportUtil.Int(ReportUtil.Val(raw, "Take_Count"));
            var takeFund = ReportUtil.Money(ReportUtil.Val(raw, "Take_Fund"));
            var backCount = ReportUtil.Int(ReportUtil.Val(raw, "Back_Count"));
            var backFund = ReportUtil.Money(ReportUtil.Val(raw, "Back_Fund"));
            var backForegift = ReportUtil.Money(ReportUtil.Val(raw, "Back_Foregift"));
            var smallFund = ReportUtil.Money(ReportUtil.Val(raw, "Small_Fund"));
            var alterCount = ReportUtil.Int(ReportUtil.Val(raw, "Alter_Count"));
            var alterFee = ReportUtil.Money(ReportUtil.Val(raw, "Alter_Fee"));
            var changeCount = ReportUtil.Int(ReportUtil.Val(raw, "Change_Count"));
            var transferCount = ReportUtil.Int(ReportUtil.Val(raw, "Transfer_Count"));
            var transferFund = ReportUtil.Money(ReportUtil.Val(raw, "Transfer_Fund"));
            var consumeCount = ReportUtil.Int(ReportUtil.Val(raw, "AllConsumeCount"));
            var consumeFund = ReportUtil.Money(ReportUtil.Val(raw, "AllConsumeMoney"));

            var openAmount = cardCharge + cardForegift;
            var refundAmount = backFund + backForegift + smallFund;
            var income = supplyFund + openAmount + (query.SubsidyAsCash ? subsidyFund : 0m);
            var expense = takeFund + refundAmount + alterFee;
            var netCash = income - expense;

            var beginBalance = BalanceAt(db, scope, query, from.AddSeconds(-1));
            var endBalance = beginBalance + income - expense;

            var incomePayload = new ReportPayload("card.report.cashier", "会计出纳报表");
            incomePayload.AsOf = ReportUtil.DateText(to);
            incomePayload.Basis = "推算";
            incomePayload.Columns.Add(ReportCol.C("opType", "业务类型", "string", 160));
            incomePayload.Columns.Add(ReportCol.C("count", "笔数", "int", 90, true));
            incomePayload.Columns.Add(ReportCol.C("amount", "金额", "money", 140, true));
            incomePayload.Columns.Add(ReportCol.C("direction", "现金方向", "string", 100));
            incomePayload.Columns.Add(ReportCol.C("ratio", "占比", "string", 160));

            var rows = new List<Dictionary<string, object>>();
            rows.Add(IncomeRow("开户（卡费 + 押金）", cardCount, openAmount, "IN", string.Empty));
            rows.Add(IncomeRow("充值", supplyCount, supplyFund, "IN", "RECHARGE"));
            rows.Add(IncomeRow("补贴", subsidyCount, subsidyFund, "IN", "SUBSIDY"));
            rows.Add(IncomeRow("取款", takeCount, takeFund, "OUT", "TAKE"));
            rows.Add(IncomeRow("销户退款", backCount, refundAmount, "OUT", "REFUND"));
            rows.Add(IncomeRow("换卡工费", alterCount, alterFee, "OUT", "ALTER"));
            rows.Add(IncomeRow("换卡（不收工费）", changeCount, 0m, "OUT", "ALTER"));
            rows.Add(IncomeRow("转账（内部划转）", transferCount, transferFund, "INNER", "TRANSFER"));
            rows.Add(IncomeRow("消费（消费侧）", consumeCount, consumeFund, "CONSUME", "CONSUME"));

            var totalAmount = rows.Sum(row => ReportUtil.Money(row["amount"]));
            if (totalAmount > 0)
            {
                foreach (var row in rows)
                {
                    row["ratio"] = decimal.Round(ReportUtil.Money(row["amount"]) / totalAmount * 100m, 2);
                }
            }

            incomePayload.Rows = rows;
            incomePayload.Total = rows.Count;
            incomePayload.Summary = new Dictionary<string, object>
            {
                { "count", rows.Sum(row => ReportUtil.Int(row["count"])) },
                { "amount", decimal.Round(totalAmount, 2) },
            };
            incomePayload.Notes.Add("收支段直接调用 st_pd_AccountRep，参数顺序和闭区间口径与 CS 相同。");
            incomePayload.Notes.Add("开户金额 = 卡费 + 押金；销户退款 = 退主账户 + 退押金 + 退小账户。");
            incomePayload.Notes.Add(query.SubsidyAsCash
                ? "补贴已计入现金净额：口径已调整，导出文件条件行记录该开关。"
                : "补贴未计入现金：补贴多为直接入账、不形成现金收付，计入会虚增现金盘点数。");
            if (scope.DeptPrefixes.Count > 0)
                incomePayload.Notes.Add("部门范围仅影响期初/期末余额推算；收支段按出纳员维度统计，与 CS 一致。");

            // 押金卡费：另一个存储过程，按卡类聚合
            var foregiftLeft = db.QueryRows("EXEC dbo.st_pd_CardForegiftCharge @UserNo, @sDateBgn, @sDateEnd",
                SqlSession.P("@UserNo", cashierNo),
                SqlSession.P("@sDateBgn", begin.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                SqlSession.P("@sDateEnd", end.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));

            var foregift = BuildForegift(db, begin, end, foregiftLeft, to);

            var cards = new Dictionary<string, object>
            {
                { "beginBalance", decimal.Round(beginBalance, 2) },
                { "income", decimal.Round(income, 2) },
                { "expense", decimal.Round(expense, 2) },
                { "endBalance", decimal.Round(endBalance, 2) },
                { "netCash", decimal.Round(netCash, 2) },
                { "payable", decimal.Round(ReportUtil.Money(ReportUtil.Val(raw, "Mny_Sum")), 2) },
                { "consumeCount", consumeCount },
                { "consumeFund", decimal.Round(consumeFund, 2) },
            };

            var result = new CashierResult();
            result.Income = incomePayload;
            result.Foregift = foregift;
            result.Cards = cards;
            result.From = ReportUtil.DateText(from);
            result.To = ReportUtil.DateText(to);
            result.CashierNo = allCashier ? null : query.CashierNo;
            result.CashierName = cashierName;
            result.SubsidyAsCash = query.SubsidyAsCash;
            result.Raw = rows;
            return result;
        }

        private static Dictionary<string, object> IncomeRow(string opType, int count, decimal amount, string direction,
            string fundType)
        {
            return new Dictionary<string, object>
            {
                { "opType", opType },
                { "count", count },
                { "amount", decimal.Round(amount, 2) },
                { "direction", direction },
                { "fundType", fundType },
                { "ratio", 0m },
            };
        }

        private static ReportPayload BuildForegift(SqlSession db, DateTime begin, DateTime end,
            List<Dictionary<string, object>> actual, DateTime to)
        {
            var payload = new ReportPayload("card.report.cashier.foregift", "押金卡费");
            payload.AsOf = ReportUtil.DateText(to);
            payload.Columns.Add(ReportCol.C("typeNo", "卡类编号", "string", 100));
            payload.Columns.Add(ReportCol.C("typeName", "卡类名称", "string", 140));
            payload.Columns.Add(ReportCol.C("foregiftShould", "押金应收", "money", 120, true));
            payload.Columns.Add(ReportCol.C("foregiftActual", "押金实收", "money", 120, true));
            payload.Columns.Add(ReportCol.C("foregiftDiff", "押金差异", "money", 110, true));
            payload.Columns.Add(ReportCol.C("chargeShould", "卡费应收", "money", 120, true));
            payload.Columns.Add(ReportCol.C("chargeActual", "卡费实收", "money", 120, true));
            payload.Columns.Add(ReportCol.C("chargeDiff", "卡费差异", "money", 110, true));
            payload.Columns.Add(ReportCol.C("alterFee", "换卡工费", "money", 120, true));
            payload.Columns.Add(ReportCol.C("backForegift", "押金退还", "money", 120, true));

            // 应收取账户信息配置（ST_CardInfo 按卡类），实收取 ST_Card 实际写入值
            var shouldRows = db.QueryRows(
                "SELECT RTRIM(Card_Type) AS typeNo, Card_Foregift AS foregiftShould, Card_Charge AS chargeShould FROM dbo.ST_CardInfo");
            var shouldMap = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in shouldRows)
            {
                var key = ReportUtil.Text(ReportUtil.Val(row, "typeNo")).Trim();
                if (key.Length == 0 || shouldMap.ContainsKey(key)) continue;
                shouldMap[key] = row;
            }

            // 押金退还：已销户人员不再有 ST_Card 记录，只能按仍可判定的卡类归集
            var backRows = db.QueryRows(@"
SELECT RTRIM(C.Type_No) AS typeNo, SUM(ISNULL(D.Back_Foregift, 0)) AS backForegift
  FROM dbo.ST_DeleteCard D
 INNER JOIN dbo.ST_Card C ON C.Person_ID = D.Person_ID
 WHERE D.Del_Date >= @bgn AND D.Del_Date <= @end
 GROUP BY C.Type_No",
                SqlSession.P("@bgn", begin), SqlSession.P("@end", end));
            var backMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in backRows)
            {
                var key = ReportUtil.Text(ReportUtil.Val(row, "typeNo")).Trim();
                if (key.Length == 0 || backMap.ContainsKey(key)) continue;
                backMap[key] = ReportUtil.Money(ReportUtil.Val(row, "backForegift"));
            }

            var rows = new List<Dictionary<string, object>>();
            foreach (var actualRow in actual)
            {
                var typeNo = ReportUtil.Text(ReportUtil.Val(actualRow, "Type_No")).Trim();
                Dictionary<string, object> shouldRow;
                shouldMap.TryGetValue(typeNo, out shouldRow);
                var foregiftShould = ReportUtil.Money(ReportUtil.Val(shouldRow, "foregiftShould"));
                var chargeShould = ReportUtil.Money(ReportUtil.Val(shouldRow, "chargeShould"));
                var foregiftActual = ReportUtil.Money(ReportUtil.Val(actualRow, "Card_Foregift"));
                var chargeActual = ReportUtil.Money(ReportUtil.Val(actualRow, "Card_Charge"));
                decimal back;
                object backValue = backMap.TryGetValue(typeNo, out back) ? (object)decimal.Round(back, 2) : null;
                rows.Add(new Dictionary<string, object>
                {
                    { "typeNo", typeNo },
                    { "typeName", ReportUtil.Text(ReportUtil.Val(actualRow, "Type_Name")) },
                    { "foregiftShould", decimal.Round(foregiftShould, 2) },
                    { "foregiftActual", decimal.Round(foregiftActual, 2) },
                    { "foregiftDiff", decimal.Round(foregiftShould - foregiftActual, 2) },
                    { "chargeShould", decimal.Round(chargeShould, 2) },
                    { "chargeActual", decimal.Round(chargeActual, 2) },
                    { "chargeDiff", decimal.Round(chargeShould - chargeActual, 2) },
                    { "alterFee", decimal.Round(ReportUtil.Money(ReportUtil.Val(actualRow, "Alter_Fee")), 2) },
                    { "backForegift", backValue },
                });
            }

            payload.Rows = rows;
            payload.Total = rows.Count;
            payload.Summary = ReportUtil.SumRows(rows, new[]
            {
                "foregiftShould", "foregiftActual", "foregiftDiff", "chargeShould", "chargeActual", "chargeDiff",
                "alterFee", "backForegift",
            });
            payload.Notes.Add("押金应收与卡费应收取账户信息配置（ST_CardInfo），实收取 ST_Card 实际写入值；差异不为 0 说明开户时覆盖了默认值。");
            payload.Notes.Add("押金退还仅列示仍可按卡类判定的部分，合计以收支段的销户退款为准。");
            return payload;
        }

        /// <summary>指定时点的部门余额合计：期初/期末共用，部门范围与数据权限一律生效。</summary>
        private static decimal BalanceAt(SqlSession db, ReportScope scope, ReportQuery query, DateTime asOf)
        {
            if (!scope.HasPermission) return 0m;
            var sql = new StringBuilder(@"
SELECT ISNULL(SUM(f.End_Fund), 0) AS amount
  FROM dbo.st_fn_PersonTransStat(-1, '2001-01-01', @end, '') f
  INNER JOIN dbo.ST_Person p ON p.Person_ID = f.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE 1 = 1");
            sql.Append(scope.DeletedFilter(query.IncludeDeleted));
            sql.Append(scope.Filter);
            var parameters = new List<SqlParameter>(scope.Parameters);
            parameters.Add(SqlSession.P("@end", asOf));
            return ReportUtil.Money(db.Scalar(sql.ToString(), parameters.ToArray()));
        }

        /// <summary>凭证摘要（4.3）：纯文本拼装，不落库、不生成编号。</summary>
        public static string VoucherText(SqlSession db, ReportScope scope, ReportQuery query,
            out decimal netCash, out string from, out string to)
        {
            var result = Cashier(db, scope, query);
            var builder = new StringBuilder();
            builder.Append("会计出纳凭证摘要　期间：").Append(result.From).Append(" 至 ").Append(result.To).Append('；')
                .Append("出纳员：").Append(result.CashierName).Append('；');
            foreach (var row in result.Raw)
            {
                var direction = ReportUtil.Text(ReportUtil.Val(row, "direction"));
                if (direction == "CONSUME" || direction == "INNER") continue;
                var amount = ReportUtil.Money(row["amount"]);
                if (amount == 0m) continue;
                builder.Append(ReportUtil.Text(ReportUtil.Val(row, "opType"))).Append(' ')
                    .Append(ReportUtil.MoneyText(amount)).Append(" 元；");
            }
            builder.Append("现金净额 ").Append(ReportUtil.MoneyText(result.Cards["netCash"])).Append(" 元；")
                .Append("期初 ").Append(ReportUtil.MoneyText(result.Cards["beginBalance"])).Append(" 元，")
                .Append("期末 ").Append(ReportUtil.MoneyText(result.Cards["endBalance"])).Append(" 元。");
            if (result.SubsidyAsCash) builder.Append("（补贴已计入现金）");
            netCash = ReportUtil.Money(result.Cards["netCash"]);
            from = result.From;
            to = result.To;
            return builder.ToString();
        }

        /* ================= 二、账户余额表（第五章） ================= */

        public static ReportPayload BalanceSummary(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var payload = new ReportPayload("card.report.balance", "账户余额表");
            var asOf = ReportUtil.ParseDate(query.AsOf) ?? DateTime.Today;
            var isToday = asOf.Date == DateTime.Today;

            payload.Columns.Add(ReportCol.C("deptNo", "部门编号", "string", 120));
            payload.Columns.Add(ReportCol.C("deptName", "部门名称", "string", 180));
            payload.Columns.Add(ReportCol.C("personCount", "人数", "int", 100, true));
            payload.Columns.Add(ReportCol.C("cardBalance", "账户余额", "money", 150, true));
            payload.Columns.Add(ReportCol.C("ratio", "占比", "string", 160));

            var rows = new List<Dictionary<string, object>>();
            var basis = isToday ? "实时" : "推算";

            if (!scope.HasPermission)
            {
                payload.Notes.Add("未配置部门权限，请联系管理员（ST_DeptRight 无 Check_State = 0 的记录）。");
            }
            else if (isToday)
            {
                // 截止日为当天：直接聚合 ST_Card.Card_Balance，与明细同源（5.2 快速分支）
                var sql = new StringBuilder(@"
SELECT d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       COUNT(DISTINCT p.Person_ID) AS personCount, SUM(ISNULL(c.Card_Balance, 0)) AS cardBalance
  FROM dbo.ST_Card c
 INNER JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
 INNER JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE 1 = 1");
                sql.Append(scope.DeletedFilter(query.IncludeDeleted));
                sql.Append(scope.Filter);
                sql.Append(" GROUP BY d.Dept_No, d.Dept_Name ORDER BY d.Dept_No");
                rows = db.QueryRows(sql.ToString(), scope.Parameters.ToArray());
                payload.Notes.Add("汇总为当前余额（直接聚合 ST_Card.Card_Balance），与明细同源。");
            }
            else
            {
                var period = asOf.ToString("yyyyMM", CultureInfo.InvariantCulture);
                var snapshotTable = ObjectExists(db, "dbo.BS_ReportSnapshot", "U");
                var snapshot = snapshotTable
                    ? db.QueryRows(@"SELECT Dept_No AS deptNo, Dept_Name AS deptName, Person_Count AS personCount,
                                            Card_Balance AS cardBalance
                                       FROM dbo.BS_ReportSnapshot
                                      WHERE Period = @period AND Snapshot_Date = @asOf
                                      ORDER BY Dept_No",
                        SqlSession.P("@period", period), SqlSession.P("@asOf", asOf.Date))
                    : new List<Dictionary<string, object>>();

                // 快照只按部门存：用户选了具体部门时按前缀过滤（并仍受数据权限约束）
                if (snapshot.Count > 0 && scope.DeptPrefixes.Count > 0)
                {
                    snapshot = snapshot.Where(row => scope.DeptPrefixes.Any(prefix =>
                        ReportUtil.Text(ReportUtil.Val(row, "deptNo"))
                            .StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToList();
                }
                if (snapshot.Count > 0 && !scope.IsAdmin)
                {
                    var allowed = AllowedDeptNos(db, scope.UserNo);
                    snapshot = snapshot.Where(row =>
                        allowed.Contains(ReportUtil.Text(ReportUtil.Val(row, "deptNo")),
                            StringComparer.OrdinalIgnoreCase)).ToList();
                }

                if (snapshot.Count > 0)
                {
                    rows = snapshot;
                    basis = "快照";
                    payload.Notes.Add("历史月份读取月结快照（BS_ReportSnapshot），与实时值不混算。");
                }
                else
                {
                    var sql = new StringBuilder(@"
SELECT d.Dept_No AS deptNo, d.Dept_Name AS deptName,
       COUNT(DISTINCT p.Person_ID) AS personCount, SUM(f.End_Fund) AS cardBalance
  FROM dbo.st_fn_PersonTransStat(-1, '2001-01-01', @end, '') f
 INNER JOIN dbo.ST_Person p ON p.Person_ID = f.Person_ID
 INNER JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE 1 = 1");
                    sql.Append(scope.DeletedFilter(query.IncludeDeleted));
                    sql.Append(scope.Filter);
                    sql.Append(" GROUP BY d.Dept_No, d.Dept_Name ORDER BY d.Dept_No");
                    var parameters = new List<SqlParameter>(scope.Parameters);
                    parameters.Add(SqlSession.P("@end", asOf.Date.AddDays(1).AddSeconds(-1)));
                    rows = db.QueryRows(sql.ToString(), parameters.ToArray());
                    payload.Notes.Add("汇总为期末推算值（st_fn_PersonTransStat 按流水累计到截止时点），与明细当前余额可能存在差异。");
                }
            }

            var totalBalance = rows.Sum(row => ReportUtil.Money(ReportUtil.Val(row, "cardBalance")));
            foreach (var row in rows)
            {
                var balance = ReportUtil.Money(ReportUtil.Val(row, "cardBalance"));
                row["cardBalance"] = decimal.Round(balance, 2);
                row["ratio"] = totalBalance > 0 ? decimal.Round(balance / totalBalance * 100m, 2) : 0m;
            }

            payload.Rows = rows;
            payload.Total = rows.Count;
            payload.Basis = basis;
            payload.AsOf = ReportUtil.DateText(asOf);
            payload.Summary = new Dictionary<string, object>
            {
                { "personCount", rows.Sum(row => ReportUtil.Int(ReportUtil.Val(row, "personCount"))) },
                { "cardBalance", decimal.Round(totalBalance, 2) },
            };
            payload.Extra["totalPersons"] = payload.Summary["personCount"];
            payload.Extra["totalBalance"] = decimal.Round(totalBalance, 2);
            return payload;
        }

        public static ReportPayload BalanceDetail(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var payload = new ReportPayload("card.report.balance", "账户余额表");
            var asOf = ReportUtil.ParseDate(query.AsOf) ?? DateTime.Today;
            var extras = ReportScope.SplitList(query.ViewColumns);
            var wantSmall = extras.Any(item => item.Equals("small", StringComparison.OrdinalIgnoreCase));
            var wantSubsidy = extras.Any(item => item.Equals("subsidy", StringComparison.OrdinalIgnoreCase));
            var wantState = extras.Any(item => item.Equals("state", StringComparison.OrdinalIgnoreCase));
            var wantEndFund = extras.Any(item => item.Equals("endFund", StringComparison.OrdinalIgnoreCase));

            payload.Columns.Add(ReportCol.C("deptNo", "部门编号", "string", 110));
            payload.Columns.Add(ReportCol.C("deptName", "部门名称", "string", 160));
            payload.Columns.Add(ReportCol.C("personNo", "人员编号", "string", 110));
            payload.Columns.Add(ReportCol.C("personName", "姓名", "string", 100));
            payload.Columns.Add(ReportCol.C("cardNo", "卡号", "string", 110));
            payload.Columns.Add(ReportCol.C("cardBalance", "账户余额", "money", 130, true));
            if (wantEndFund) payload.Columns.Add(ReportCol.C("endFund", "期末余额", "money", 130, true));
            if (wantSmall) payload.Columns.Add(ReportCol.C("smallBalance", "小账户余额", "money", 130));
            if (wantSubsidy) payload.Columns.Add(ReportCol.C("subsidyFund", "补贴余额", "money", 130));
            if (wantState) payload.Columns.Add(ReportCol.C("cardState", "卡状态", "state", 90));

            var where = new StringBuilder(" WHERE 1 = 1");
            where.Append(scope.DeletedFilter(query.IncludeDeleted));
            where.Append(scope.Filter);
            var parameters = new List<SqlParameter>(scope.Parameters);
            if (!string.IsNullOrWhiteSpace(query.Keyword))
            {
                where.Append(" AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + query.Keyword.Trim() + "%"));
            }

            var from = new StringBuilder(@"
  FROM dbo.ST_Card c
 INNER JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
 INNER JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID");

            var select = new StringBuilder(@"
SELECT d.Dept_No AS deptNo, d.Dept_Name AS deptName, p.Person_No AS personNo, p.Person_Name AS personName,
       p.Card_No AS cardNo, p.Person_ID AS personId, ISNULL(p.Is_Del, 0) AS isDel,
       c.Card_Balance AS cardBalance");
            if (wantSmall) select.Append(", ISNULL(c.Card_SmallBalance, 0) AS smallBalance");
            if (wantSubsidy) select.Append(", ISNULL(c.Subsidy_Fund, 0) AS subsidyFund");
            if (wantState) select.Append(", ISNULL(c.Card_State, 0) AS cardState");
            if (wantEndFund)
            {
                select.Append(@",
       ISNULL((SELECT SUM(f.End_Fund) FROM dbo.st_fn_PersonTransStat(c.Person_ID, '2001-01-01', @end, '') f), 0) AS endFund");
                parameters.Add(SqlSession.P("@end", asOf.Date.AddDays(1).AddSeconds(-1)));
            }

            var total = db.ScalarInt("SELECT COUNT(1)" + from + where, parameters.ToArray());
            var totals = db.QuerySingleRow(@"
SELECT ISNULL(SUM(c.Card_Balance), 0) AS cardBalance" +
                (wantSmall ? ", ISNULL(SUM(c.Card_SmallBalance), 0) AS smallBalance" : string.Empty) +
                (wantSubsidy ? ", ISNULL(SUM(c.Subsidy_Fund), 0) AS subsidyFund" : string.Empty) +
                from + where, parameters.ToArray());

            parameters.Add(SqlSession.P("@offset", Math.Max(0, (query.Page - 1) * query.PageSize)));
            parameters.Add(SqlSession.P("@size", query.PageSize));

            // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH），按 Dept_No、Person_No 稳定排序
            var rows = db.QueryRows("SELECT * FROM (" + select + ", ROW_NUMBER() OVER (ORDER BY d.Dept_No, p.Person_No) AS __rn"
                + from + where + ") t WHERE t.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

            foreach (var row in rows)
            {
                row.Remove("__rn");
                row["cardBalance"] = decimal.Round(ReportUtil.Money(ReportUtil.Val(row, "cardBalance")), 2);
                if (wantEndFund) row["endFund"] = decimal.Round(ReportUtil.Money(ReportUtil.Val(row, "endFund")), 2);
                if (wantSmall) row["smallBalance"] = decimal.Round(ReportUtil.Money(ReportUtil.Val(row, "smallBalance")), 2);
                if (wantSubsidy) row["subsidyFund"] = decimal.Round(ReportUtil.Money(ReportUtil.Val(row, "subsidyFund")), 2);
            }

            payload.Rows = rows;
            payload.Total = total;
            payload.Page = query.Page;
            payload.PageSize = query.PageSize;
            payload.Summary = ReportUtil.SumRows(rows, ReportUtil.SumKeys(payload.Columns));
            if (totals != null)
            {
                var totalRow = new Dictionary<string, object>();
                foreach (var item in totals)
                {
                    totalRow[item.Key] = decimal.Round(ReportUtil.Money(item.Value), 2);
                }
                payload.Totals = totalRow;
            }
            payload.Basis = asOf.Date == DateTime.Today ? "实时" : "推算";
            payload.AsOf = ReportUtil.DateText(asOf);
            payload.Notes.Add("账户余额为当前值（ST_Card.Card_Balance）；期末余额按截止日调用 st_fn_PersonTransStat 推算，两者口径不同。");
            payload.Notes.Add("附加列（小账户、补贴）不参与合计：CS 的部门合计只合计主账户。");
            payload.Notes.Add("明细默认不含注销人员；含注销人员时行以灰色呈现并标注。");
            return payload;
        }

        private static List<string> AllowedDeptNos(SqlSession db, string userNo)
        {
            try
            {
                var rows = db.QueryRows(@"
SELECT DISTINCT d.Dept_No AS deptNo
  FROM dbo.ST_DeptRight r
 INNER JOIN dbo.ST_Department d ON d.Dept_ID = r.Dept_ID
 WHERE r.Check_State = 0 AND r.User_No = @u", SqlSession.P("@u", userNo));
                return rows.Select(row => ReportUtil.Text(ReportUtil.Val(row, "deptNo"))).ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        /* ================= 三、卡状态统计表（第六章） ================= */

        public static ReportPayload CardState(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var payload = new ReportPayload("card.report.cardState", "卡状态统计表");
            var from = ReportUtil.ParseDate(query.From) ?? DateTime.Today;
            var to = ReportUtil.ParseDate(query.To) ?? from;
            DateTime begin, end;
            ReportUtil.ToClosedRange(from, to, out begin, out end);
            var mode = string.Equals(query.Mode, "stock", StringComparison.OrdinalIgnoreCase) ? "stock" : "opendate";
            var typeNos = ReportScope.SplitList(query.TypeNos);

            payload.Columns.Add(ReportCol.C("deptNo", "部门编号", "string", 110));
            payload.Columns.Add(ReportCol.C("deptName", "部门名称", "string", 170));
            payload.Columns.Add(ReportCol.C("typeNo", "卡类编号", "string", 100));
            payload.Columns.Add(ReportCol.C("typeName", "卡类名称", "string", 130));
            payload.Columns.Add(ReportCol.C("cardCount", "卡数", "int", 90, true));
            payload.Columns.Add(ReportCol.C("usingCount", "正常", "int", 90, true));
            payload.Columns.Add(ReportCol.C("lossCount", "挂失", "int", 90, true));
            payload.Columns.Add(ReportCol.C("logoutCount", "注销", "int", 90, true));
            payload.Columns.Add(ReportCol.C("lossRate", "挂失率", "string", 110));

            var rows = new List<Dictionary<string, object>>();

            if (!scope.HasPermission)
            {
                payload.Notes.Add("未配置部门权限，请联系管理员。");
            }
            else if (mode == "opendate")
            {
                // 调用 CS 过程：部门参数必须「编号 + 名称」成对传入；全选传 AllDepartments/所有部门
                var deptIds = new List<string>();
                var deptNames = new List<string>();
                if (scope.DeptPrefixes.Count == 0)
                {
                    deptIds.Add("AllDepartments");
                    deptNames.Add("所有部门");
                }
                else
                {
                    var allowed = scope.IsAdmin ? null : AllowedDeptIds(db, scope.UserNo);
                    var deptRows = db.QueryRows(@"
SELECT Dept_ID AS deptId, Dept_No AS deptNo, Dept_Name AS deptName
  FROM dbo.ST_Department WHERE ISNULL(Is_Del, 0) = 0");
                    foreach (var deptRow in deptRows)
                    {
                        var deptNo = ReportUtil.Text(ReportUtil.Val(deptRow, "deptNo"));
                        var deptId = ReportUtil.Int(ReportUtil.Val(deptRow, "deptId"));
                        if (!scope.DeptPrefixes.Any(prefix => deptNo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
                        if (allowed != null && !allowed.Contains(deptId)) continue;
                        deptIds.Add(deptId.ToString(CultureInfo.InvariantCulture));
                        deptNames.Add(ReportUtil.Text(ReportUtil.Val(deptRow, "deptName")));
                    }
                    if (deptIds.Count == 0)
                    {
                        payload.Rows = rows;
                        payload.Basis = "opendate";
                        payload.Notes.Add("所选部门不在数据权限范围内，未取到数据。");
                        payload.Extra["mode"] = mode;
                        payload.Extra["totals"] = new Dictionary<string, object>
                        {
                            { "cardCount", 0 }, { "usingCount", 0 }, { "lossCount", 0 }, { "logoutCount", 0 },
                        };
                        payload.Extra["lossWarnRate"] = ReportUtil.Number(CardLookup.ConfigValue(db, "Report.LossRate.Warn", "0.05"), 0.05m);
                        payload.Extra["compareAvailable"] = false;
                        return payload;
                    }
                }

                var procRows = db.QueryRows("EXEC dbo.st_pd_CardStatusRep @UserNo, @DeptID, @DeptName, @DateBgn, @DateEnd",
                    SqlSession.P("@UserNo", scope.UserNo),
                    SqlSession.P("@DeptID", string.Join(",", deptIds)),
                    SqlSession.P("@DeptName", string.Join(",", deptNames)),
                    SqlSession.P("@DateBgn", begin),
                    SqlSession.P("@DateEnd", end));

                var deptNameToNo = DeptNameNoMap(db);
                var typeNameMap = CardTypeMap(db);
                foreach (var procRow in procRows)
                {
                    var deptName = ReportUtil.Text(ReportUtil.Val(procRow, "Dept_Name"));
                    var cardCount = ReportUtil.Int(ReportUtil.Val(procRow, "Card_Count"));
                    var usingCount = ReportUtil.Int(ReportUtil.Val(procRow, "Using_Count"));
                    var lossCount = ReportUtil.Int(ReportUtil.Val(procRow, "Loss_Count"));
                    var logoutCount = ReportUtil.Int(ReportUtil.Val(procRow, "Logout_Count"));
                    string deptNo;
                    deptNameToNo.TryGetValue(deptName, out deptNo);
                    rows.Add(new Dictionary<string, object>
                    {
                        { "deptNo", deptNo ?? string.Empty },
                        { "deptName", deptName },
                        { "typeNo", string.Empty },
                        { "typeName", "全部卡类" },
                        { "cardCount", cardCount },
                        { "usingCount", usingCount },
                        { "lossCount", lossCount },
                        { "logoutCount", logoutCount },
                        { "lossRate", cardCount > 0 ? decimal.Round((decimal)lossCount / cardCount * 100m, 2) : 0m },
                    });
                }
                payload.Basis = "opendate";
                payload.Notes.Add("按开户日期口径：调用 st_pd_CardStatusRep，统计区间内新开户与销户的卡片，不是全部存量卡的当前状态。");
                payload.Notes.Add("注销（2）来自 ST_DeleteCard 的销户记录；冻结（ST_DisableCard）不在本报表口径内。");
                payload.Extra["typeOptions"] = TypeOptions(typeNameMap);
            }
            else
            {
                // 按当前存量：直读 ST_Card（0 正常、1 挂失），注销以 ST_DeleteCard 补齐
                var sql = new StringBuilder(@"
WITH A AS (
    SELECT c.Person_ID, ISNULL(c.Card_State, 0) AS Card_State, c.Type_No, t.Type_Name
      FROM dbo.ST_Card c
      LEFT JOIN dbo.ST_CardType t ON t.Type_No = c.Type_No
    UNION ALL
    SELECT dc.Person_ID, 2 AS Card_State, NULL AS Type_No, NULL AS Type_Name
      FROM dbo.ST_DeleteCard dc
     WHERE NOT EXISTS (SELECT 1 FROM dbo.ST_Card c2 WHERE c2.Person_ID = dc.Person_ID)
       AND NOT EXISTS (SELECT 1 FROM dbo.ST_DeleteCard d2
                        WHERE d2.Person_ID = dc.Person_ID AND d2.Del_Date > dc.Del_Date)
)
SELECT d.Dept_No AS deptNo, d.Dept_Name AS deptName, A.Type_No AS typeNo,
       ISNULL(A.Type_Name, '未分类') AS typeName,
       COUNT(1) AS cardCount,
       SUM(CASE WHEN A.Card_State = 0 THEN 1 ELSE 0 END) AS usingCount,
       SUM(CASE WHEN A.Card_State = 1 THEN 1 ELSE 0 END) AS lossCount,
       SUM(CASE WHEN A.Card_State = 2 THEN 1 ELSE 0 END) AS logoutCount
  FROM A
 INNER JOIN dbo.ST_Person p ON p.Person_ID = A.Person_ID
 INNER JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 WHERE 1 = 1");
                sql.Append(scope.DeletedFilter(query.IncludeDeleted));
                sql.Append(scope.Filter);
                if (typeNos.Count > 0)
                {
                    var likes = new List<string>();
                    for (var i = 0; i < typeNos.Count; i++)
                    {
                        var name = "@type" + i.ToString(CultureInfo.InvariantCulture);
                        likes.Add("A.Type_No = " + name);
                        scope.Parameters.Add(SqlSession.P(name, typeNos[i]));
                    }
                    sql.Append(" AND (").Append(string.Join(" OR ", likes)).Append(')');
                }
                sql.Append(" GROUP BY d.Dept_No, d.Dept_Name, A.Type_No, ISNULL(A.Type_Name, '未分类')");
                sql.Append(" ORDER BY d.Dept_No, A.Type_No");

                var stockRows = db.QueryRows(sql.ToString(), scope.Parameters.ToArray());
                foreach (var stockRow in stockRows)
                {
                    var cardCount = ReportUtil.Int(ReportUtil.Val(stockRow, "cardCount"));
                    var lossCount = ReportUtil.Int(ReportUtil.Val(stockRow, "lossCount"));
                    stockRow["lossRate"] = cardCount > 0 ? decimal.Round((decimal)lossCount / cardCount * 100m, 2) : 0m;
                    rows.Add(stockRow);
                }
                payload.Basis = "stock";
                payload.Notes.Add("按当前存量口径：直读 ST_Card.Card_State（0 正常、1 挂失），注销以 ST_DeleteCard 无卡记录者补齐。");
                payload.Notes.Add("该口径为 BS 新增，与「按开户日期」的数字不要求相等，请勿直接对比。");
                payload.Extra["typeOptions"] = TypeOptions(CardTypeMap(db));
            }

            var totals = new Dictionary<string, object>
            {
                { "cardCount", rows.Sum(row => ReportUtil.Int(ReportUtil.Val(row, "cardCount"))) },
                { "usingCount", rows.Sum(row => ReportUtil.Int(ReportUtil.Val(row, "usingCount"))) },
                { "lossCount", rows.Sum(row => ReportUtil.Int(ReportUtil.Val(row, "lossCount"))) },
                { "logoutCount", rows.Sum(row => ReportUtil.Int(ReportUtil.Val(row, "logoutCount"))) },
            };

            // 环比：同口径、同长度周期，按月对月；opendate 口径不提供（区间语义不同）
            Dictionary<string, object> prevTotals = null;
            var compareAvailable = query.Compare && mode == "stock";
            if (compareAvailable)
            {
                var prevTo = from.AddDays(-1);
                var prevFrom = new DateTime(prevTo.Year, prevTo.Month, 1);
                var prevQuery = new ReportQuery
                {
                    From = ReportUtil.DateText(prevFrom),
                    To = ReportUtil.DateText(prevTo),
                    DeptNos = query.DeptNos,
                    IncludeDeleted = query.IncludeDeleted,
                    TypeNos = query.TypeNos,
                    Mode = "stock",
                };
                var prev = CardState(db, scope, prevQuery);
                object totalsValue;
                if (prev.Extra.TryGetValue("totals", out totalsValue))
                    prevTotals = totalsValue as Dictionary<string, object>;
            }

            payload.Rows = rows;
            payload.Total = rows.Count;
            payload.Summary = totals;
            payload.Totals = totals;
            payload.Extra["mode"] = mode;
            payload.Extra["totals"] = totals;
            payload.Extra["prevTotals"] = prevTotals;
            payload.Extra["compareAvailable"] = compareAvailable;
            payload.Extra["lossWarnRate"] = ReportUtil.Number(CardLookup.ConfigValue(db, "Report.LossRate.Warn", "0.05"), 0.05m);
            payload.Extra["compare"] = query.Compare;
            payload.AsOf = ReportUtil.DateText(to);
            return payload;
        }

        private static List<Dictionary<string, object>> TypeOptions(Dictionary<string, string> map)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var item in map)
            {
                list.Add(new Dictionary<string, object>
                {
                    { "typeNo", item.Key },
                    { "typeName", item.Value },
                });
            }
            return list;
        }

        /// <summary>近 12 期趋势：只在本报表口径内计算，不与消费管理的发卡趋势混用（6.3）。</summary>
        public static Dictionary<string, object> CardStateTrend(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var mode = string.Equals(query.Mode, "stock", StringComparison.OrdinalIgnoreCase) ? "stock" : "opendate";
            var anchor = ReportUtil.ParseDate(query.To) ?? DateTime.Today;
            var points = new List<Dictionary<string, object>>();

            for (var offset = 11; offset >= 0; offset--)
            {
                var monthEnd = new DateTime(anchor.Year, anchor.Month, 1).AddMonths(-offset + 1).AddDays(-1);
                var monthStart = new DateTime(monthEnd.Year, monthEnd.Month, 1);
                var periodQuery = new ReportQuery
                {
                    From = ReportUtil.DateText(monthStart),
                    To = ReportUtil.DateText(monthEnd),
                    DeptNos = query.DeptNos,
                    IncludeDeleted = query.IncludeDeleted,
                    TypeNos = query.TypeNos,
                    Mode = mode,
                };
                var monthly = CardState(db, scope, periodQuery);
                object totalsValue;
                Dictionary<string, object> totals = monthly.Extra.TryGetValue("totals", out totalsValue)
                    ? totalsValue as Dictionary<string, object>
                    : null;
                points.Add(new Dictionary<string, object>
                {
                    { "period", monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture) },
                    { "cardCount", ReportUtil.Int(ReportUtil.Val(totals, "cardCount")) },
                    { "lossCount", ReportUtil.Int(ReportUtil.Val(totals, "lossCount")) },
                });
            }

            return new Dictionary<string, object>
            {
                { "mode", mode },
                { "points", points },
            };
        }

        private static List<int> AllowedDeptIds(SqlSession db, string userNo)
        {
            try
            {
                var rows = db.QueryRows(
                    "SELECT DISTINCT Dept_ID AS deptId FROM dbo.ST_DeptRight WHERE Check_State = 0 AND User_No = @u",
                    SqlSession.P("@u", userNo));
                return rows.Select(row => ReportUtil.Int(ReportUtil.Val(row, "deptId"))).ToList();
            }
            catch
            {
                return null;
            }
        }

        private static Dictionary<string, string> DeptNameNoMap(SqlSession db)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var rows = db.QueryRows("SELECT Dept_No AS deptNo, Dept_Name AS deptName FROM dbo.ST_Department");
                foreach (var row in rows)
                {
                    var name = ReportUtil.Text(ReportUtil.Val(row, "deptName")).Trim();
                    if (name.Length == 0 || map.ContainsKey(name)) continue;
                    map[name] = ReportUtil.Text(ReportUtil.Val(row, "deptNo")).Trim();
                }
            }
            catch
            {
                // 部门表结构差异时退化为按名称展示
            }
            return map;
        }

        private static Dictionary<string, string> CardTypeMap(SqlSession db)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var rows = db.QueryRows("SELECT RTRIM(Type_No) AS typeNo, Type_Name AS typeName FROM dbo.ST_CardType");
                foreach (var row in rows)
                {
                    var no = ReportUtil.Text(ReportUtil.Val(row, "typeNo")).Trim();
                    if (no.Length == 0) continue;
                    map[no] = ReportUtil.Text(ReportUtil.Val(row, "typeName")).Trim();
                }
            }
            catch
            {
                // ST_CardType 缺失时卡类选择为空
            }
            return map;
        }

        /* ================= 四、资金明细报表（第七章） ================= */

        private sealed class FundSource
        {
            public string Code { get; set; }
            public string Label { get; set; }
            public string Direction { get; set; }
            public string LiveTable { get; set; }
            public string HistoryTable { get; set; }
            public string DateColumn { get; set; }
            public string AmountExpr { get; set; }
            public string BalanceExpr { get; set; }
            public string UserExpr { get; set; }
            public string RemarkExpr { get; set; }
            public string CardNoExpr { get; set; }
        }

        private static readonly FundSource[] FundSources =
        {
            new FundSource
            {
                Code = "RECHARGE", Label = "充值", Direction = "IN",
                LiveTable = "dbo.ST_SupplyFund", HistoryTable = "dbo.ST_SupplyFundHistory",
                DateColumn = "Supply_Date", AmountExpr = "f.Supply_Fund", BalanceExpr = "f.Card_Balance",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark",
            },
            new FundSource
            {
                Code = "TAKE", Label = "取款", Direction = "OUT",
                LiveTable = "dbo.ST_TakeFund", HistoryTable = "dbo.ST_TakeFundHistory",
                DateColumn = "Take_Date", AmountExpr = "f.Take_Fund", BalanceExpr = "f.Card_Balance",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark",
            },
            new FundSource
            {
                Code = "TRANSFER", Label = "转账", Direction = "INNER",
                LiveTable = "dbo.ST_TransferAccount", HistoryTable = "dbo.ST_TransferAccountHistory",
                DateColumn = "Transfer_Date", AmountExpr = "f.Transfer_Fund", BalanceExpr = "f.Card_Balance",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark",
            },
            new FundSource
            {
                Code = "SUBSIDY", Label = "补贴", Direction = "IN",
                LiveTable = "dbo.ST_Subsidy", HistoryTable = "dbo.ST_SubsidyHistory",
                DateColumn = "Subsidy_Date", AmountExpr = "f.Subsidy_Fund", BalanceExpr = "CAST(NULL AS money)",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark",
            },
            new FundSource
            {
                Code = "CONSUME", Label = "消费", Direction = "CONSUME",
                LiveTable = "dbo.XF_Consume", HistoryTable = "dbo.XF_ConsumeHistory",
                // Before_Fund 现为“折扣前消费金额”，不再表示余额；消费前的库余额由“消费后库余额 + 本笔金额”反弹得到
                DateColumn = "Consume_Time", AmountExpr = "f.Consume_Fund",
                BalanceExpr = "ISNULL(f.DB_Balance, f.Card_Balance) + f.Consume_Fund",
                // XF_Consume 无卡号列（只有 MOC_No 设备号），卡号回退到人员当前卡号
                UserExpr = "f.MOC_No", RemarkExpr = "f.Remark",
            },
            new FundSource
            {
                Code = "REFUND", Label = "销户退款", Direction = "OUT",
                LiveTable = "dbo.ST_DeleteCard", HistoryTable = "dbo.ST_DeleteCardHistory",
                DateColumn = "Del_Date", AmountExpr = "(f.Back_Fund + ISNULL(f.Back_SmallFund, 0))",
                BalanceExpr = "CAST(NULL AS money)",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark", CardNoExpr = "f.Card_No",
            },
            new FundSource
            {
                Code = "ALTER", Label = "换卡工费", Direction = "OUT",
                LiveTable = "dbo.ST_AlterCard", HistoryTable = "dbo.ST_AlterCardHistory",
                DateColumn = "Alter_Date", AmountExpr = "f.Alter_Fee", BalanceExpr = "CAST(NULL AS money)",
                UserExpr = "f.User_No", RemarkExpr = "f.Remark", CardNoExpr = "f.Card_No",
            },
        };

        public static ReportPayload FundDetail(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var payload = new ReportPayload("card.report.fundDetail", "资金明细报表");
            var from = ReportUtil.ParseDate(query.From) ?? DateTime.Today;
            var to = ReportUtil.ParseDate(query.To) ?? from;
            var types = ReportScope.SplitList(query.Types).Select(item => item.ToUpperInvariant()).ToList();
            var direction = (query.Direction ?? string.Empty).Trim().ToUpperInvariant();

            payload.Columns.Add(ReportCol.C("opTime", "时间", "string", 150));
            payload.Columns.Add(ReportCol.C("opType", "类型", "string", 110));
            payload.Columns.Add(ReportCol.C("personNo", "人员编号", "string", 110));
            payload.Columns.Add(ReportCol.C("personName", "姓名", "string", 100));
            payload.Columns.Add(ReportCol.C("cardNo", "卡号", "string", 110));
            payload.Columns.Add(ReportCol.C("amount", "金额", "money", 120, true));
            payload.Columns.Add(ReportCol.C("direction", "方向", "string", 90));
            payload.Columns.Add(ReportCol.C("balanceAfter", "操作后余额", "money", 130));
            payload.Columns.Add(ReportCol.C("opUser", "操作员", "string", 100));
            payload.Columns.Add(ReportCol.C("srcTable", "来源表", "string", 150));
            payload.Columns.Add(ReportCol.C("remark", "备注", "string", 160));

            if (!scope.HasPermission)
            {
                payload.Notes.Add("未配置部门权限，请联系管理员。");
                payload.Page = query.Page;
                payload.PageSize = query.PageSize;
                return payload;
            }

            var scopeParams = scope.ApplyPersonScope(db, query);
            var scopeCount = db.ScalarInt("SELECT COUNT(1) FROM #Scope");
            if (scopeCount == 0)
            {
                payload.Notes.Add("筛选后的人员集合为空，未查询流水表。");
                payload.Page = query.Page;
                payload.PageSize = query.PageSize;
                return payload;
            }

            // 归档切换点：区间整体早于在线保留期时改读 History 表（7.3、12.4）
            var historyFrom = ReportUtil.ParseDate(CardLookup.ConfigValue(db, "Report.FundDetail.HistoryFrom", string.Empty));
            var useHistory = historyFrom != null && to < historyFrom.Value;

            var sources = FundSources
                .Where(source => types.Count == 0 || types.Contains(source.Code, StringComparer.Ordinal))
                .Where(source => string.IsNullOrEmpty(direction) || source.Direction == direction)
                .ToList();

            var pageSize = ReportUtil.Clamp(query.PageSize, 1, 200);
            var page = Math.Max(1, query.Page);
            var take = pageSize * page;
            var scanLimit = CardLookup.ConfigInt(db, "Report.FundDetail.ScanLimit", 200000);

            var merged = new List<Dictionary<string, object>>();
            var totalCount = 0;
            foreach (var source in sources)
            {
                var table = useHistory ? source.HistoryTable : source.LiveTable;
                var sql = new StringBuilder();
                sql.Append("SELECT TOP (@take) '").Append(source.Code).Append("' AS opTypeCode, '")
                    .Append(source.Label).Append("' AS opType, f.ID_KEY AS idKey, f.Person_ID AS personId, ")
                    .Append(source.DateColumn).Append(" AS opTime, ").Append(source.AmountExpr).Append(" AS amount, ")
                    .Append(source.BalanceExpr).Append(" AS beforeBalance, ");
                sql.Append(source.UserExpr == null ? "CAST(NULL AS varchar(20))" : source.UserExpr).Append(" AS opUser, ");
                sql.Append(source.RemarkExpr == null ? "CAST(NULL AS varchar(50))" : source.RemarkExpr).Append(" AS remark, ");
                sql.Append(source.CardNoExpr == null ? "CAST(NULL AS varchar(12))" : source.CardNoExpr).Append(" AS cardNo, '")
                    .Append(table.Replace("dbo.", string.Empty)).Append("' AS srcTable, '")
                    .Append(source.Direction).Append("' AS direction ");
                sql.Append("FROM ").Append(table).Append(@" f
 INNER JOIN dbo.ST_Person p ON p.Person_ID = f.Person_ID
  WHERE f.").Append(source.DateColumn).Append(" >= @bgn AND f.").Append(source.DateColumn).Append(" < @toEnd");
                sql.Append(" AND f.Person_ID IN (SELECT Person_ID FROM #Scope)");
                sql.Append(" ORDER BY f.").Append(source.DateColumn).Append(" ASC, f.ID_KEY ASC");

                var parameters = new List<SqlParameter>(scopeParams);
                parameters.Add(SqlSession.P("@bgn", from.Date));
                parameters.Add(SqlSession.P("@toEnd", to.Date.AddDays(1)));
                parameters.Add(SqlSession.P("@take", take));

                var countSql = new StringBuilder();
                countSql.Append("SELECT COUNT(1) FROM ").Append(table).Append(" f WHERE f.")
                    .Append(source.DateColumn).Append(" >= @bgn AND f.").Append(source.DateColumn).Append(" < @toEnd")
                    .Append(" AND f.Person_ID IN (SELECT Person_ID FROM #Scope)");
                var count = db.ScalarInt(countSql.ToString(),
                    SqlSession.P("@bgn", from.Date), SqlSession.P("@toEnd", to.Date.AddDays(1)));
                if (count > scanLimit)
                    throw new ReportScanLimitException("单次扫描行数超过上限（" + scanLimit + "），请增加筛选条件");

                totalCount += count;
                merged.AddRange(db.QueryRows(sql.ToString(), parameters.ToArray()));
            }

            // 服务端归并：按时间升序、各表 ID_KEY 次序键稳定排序（7.6）
            var ordered = merged
                .OrderBy(row => ReportUtil.Val(row, "opTime") is DateTime ? (DateTime)ReportUtil.Val(row, "opTime") : DateTime.MinValue)
                .ThenBy(row => ReportUtil.Int(ReportUtil.Val(row, "idKey")))
                .ToList();

            var pageRows = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

            // 人员与卡号补充：销户 / 换卡的卡号取表内值，其余取 ST_Person.Card_No
            var personIds = pageRows.Select(row => ReportUtil.Int(ReportUtil.Val(row, "personId"))).Distinct().ToList();
            var personMap = LoadPersons(db, personIds);

            var resultRows = new List<Dictionary<string, object>>();
            foreach (var row in pageRows)
            {
                var personId = ReportUtil.Int(ReportUtil.Val(row, "personId"));
                PersonInfo person;
                personMap.TryGetValue(personId, out person);
                var amount = ReportUtil.Money(ReportUtil.Val(row, "amount"));
                var directionCode = ReportUtil.Text(ReportUtil.Val(row, "direction"));
                var signed = directionCode == "OUT" || directionCode == "CONSUME" ? -Math.Abs(amount) : amount;
                var beforeBalance = ReportUtil.Val(row, "beforeBalance");
                object balanceAfter = null;
                if (beforeBalance != null && directionCode != "INNER")
                {
                    balanceAfter = directionCode == "OUT" || directionCode == "CONSUME"
                        ? decimal.Round(ReportUtil.Money(beforeBalance) - Math.Abs(amount), 2)
                        : decimal.Round(ReportUtil.Money(beforeBalance) + amount, 2);
                }

                var cardNo = ReportUtil.Text(ReportUtil.Val(row, "cardNo"));
                if (cardNo.Length == 0 && person != null)
                {
                    cardNo = person.CardNo;
                }
                var opTime = ReportUtil.Val(row, "opTime");
                resultRows.Add(new Dictionary<string, object>
                {
                    { "opTime", opTime is DateTime
                        ? ((DateTime)opTime).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        : ReportUtil.Text(opTime) },
                    { "opType", ReportUtil.Val(row, "opType") },
                    { "opTypeCode", ReportUtil.Val(row, "opTypeCode") },
                    { "personId", personId },
                    { "personNo", person == null ? null : person.PersonNo },
                    { "personName", person == null ? null : person.PersonName },
                    { "cardNo", cardNo },
                    { "amount", decimal.Round(signed, 2) },
                    { "direction", directionCode },
                    { "balanceAfter", balanceAfter },
                    { "opUser", ReportUtil.Val(row, "opUser") },
                    { "srcTable", ReportUtil.Val(row, "srcTable") },
                    { "remark", ReportUtil.Val(row, "remark") },
                    { "idKey", ReportUtil.Val(row, "idKey") },
                });
            }

            payload.Rows = resultRows;
            payload.Total = totalCount;
            payload.Page = page;
            payload.PageSize = pageSize;
            payload.Summary = ReportUtil.SumRows(resultRows, new[] { "amount" });
            payload.AsOf = ReportUtil.DateText(to);
            payload.Notes.Add("余额为推算值，仅供比对：各流水表记录的是操作前余额，报表按方向加减本次金额得到操作后余额。");
            payload.Notes.Add("转账为内部划转，不计入收支净额；消费单列为消费侧，不与现金侧混算。");
            if (useHistory)
                payload.Notes.Add("查询区间早于在线保留期，数据取自各表 History 归档表。");
            else if (historyFrom != null && from < historyFrom.Value)
                payload.Notes.Add("查询区间跨越归档切换点（" + ReportUtil.DateText(historyFrom.Value) +
                                  "）：报表按在线表口径统计，更早的明细请缩小范围单独查询。");
            payload.Notes.Add("消费流水的纠错结果不在此报表，请看消费管理的纠错报表。");
            payload.Extra["historyFrom"] = historyFrom == null ? null : ReportUtil.DateText(historyFrom.Value);
            return payload;
        }

        public static Dictionary<string, object> FundSummary(SqlSession db, ReportScope scope, ReportQuery query)
        {
            // 合计不受分页影响：复用明细生成，但按全部匹配记录累加方向金额（7.5）
            var from = ReportUtil.ParseDate(query.From) ?? DateTime.Today;
            var to = ReportUtil.ParseDate(query.To) ?? from;
            var types = ReportScope.SplitList(query.Types).Select(item => item.ToUpperInvariant()).ToList();
            var direction = (query.Direction ?? string.Empty).Trim().ToUpperInvariant();

            var summary = new Dictionary<string, object>
            {
                { "income", 0m }, { "expense", 0m }, { "net", 0m }, { "consume", 0m }, { "count", 0 },
            };
            if (!scope.HasPermission) return summary;

            var listQuery = new ReportQuery
            {
                From = query.From,
                To = query.To,
                DeptNos = query.DeptNos,
                IncludeDeleted = query.IncludeDeleted,
                Types = query.Types,
                Direction = query.Direction,
                Keyword = query.Keyword,
                Page = 1,
                PageSize = 200,
            };
            scope.ApplyPersonScope(db, listQuery);

            var useHistory = false;
            var historyFrom = ReportUtil.ParseDate(CardLookup.ConfigValue(db, "Report.FundDetail.HistoryFrom", string.Empty));
            if (historyFrom != null && to < historyFrom.Value) useHistory = true;

            foreach (var source in FundSources)
            {
                if (types.Count > 0 && !types.Contains(source.Code, StringComparer.Ordinal)) continue;
                if (!string.IsNullOrEmpty(direction) && source.Direction != direction) continue;

                var table = useHistory ? source.HistoryTable : source.LiveTable;
                var sql = new StringBuilder();
                sql.Append("SELECT COUNT(1) AS rowCount, ISNULL(SUM(").Append(source.AmountExpr).Append("), 0) AS amount FROM ")
                    .Append(table).Append(" f WHERE f.").Append(source.DateColumn).Append(" >= @bgn AND f.")
                    .Append(source.DateColumn).Append(" < @toEnd AND f.Person_ID IN (SELECT Person_ID FROM #Scope)");
                var row = db.QuerySingleRow(sql.ToString(),
                    SqlSession.P("@bgn", from.Date), SqlSession.P("@toEnd", to.Date.AddDays(1)));
                var count = ReportUtil.Int(ReportUtil.Val(row, "rowCount"));
                var amount = Math.Abs(ReportUtil.Money(ReportUtil.Val(row, "amount")));
                summary["count"] = ReportUtil.Int(summary["count"]) + count;
                if (source.Direction == "IN")
                    summary["income"] = ReportUtil.Money(summary["income"]) + amount;
                else if (source.Direction == "OUT")
                    summary["expense"] = ReportUtil.Money(summary["expense"]) + amount;
                else if (source.Direction == "CONSUME")
                    summary["consume"] = ReportUtil.Money(summary["consume"]) + amount;
            }

            summary["income"] = decimal.Round(ReportUtil.Money(summary["income"]), 2);
            summary["expense"] = decimal.Round(ReportUtil.Money(summary["expense"]), 2);
            summary["consume"] = decimal.Round(ReportUtil.Money(summary["consume"]), 2);
            summary["net"] = decimal.Round(ReportUtil.Money(summary["income"]) - ReportUtil.Money(summary["expense"]), 2);
            return summary;
        }

        private sealed class PersonInfo
        {
            public string PersonNo { get; set; }
            public string PersonName { get; set; }
            public string CardNo { get; set; }
            public int PersonId { get; set; }
        }

        private static Dictionary<int, PersonInfo> LoadPersons(SqlSession db, List<int> personIds)
        {
            var map = new Dictionary<int, PersonInfo>();
            if (personIds.Count == 0) return map;
            var placeholders = string.Join(",",
                personIds.Select((_, index) => "@p" + index.ToString(CultureInfo.InvariantCulture)));
            var parameters = personIds.Select((id, index) =>
                SqlSession.P("@p" + index.ToString(CultureInfo.InvariantCulture), id)).ToArray();
            try
            {
                var rows = db.QueryRows(
                    "SELECT Person_ID AS personId, Person_No AS personNo, Person_Name AS personName, Card_No AS cardNo " +
                    "FROM dbo.ST_Person WHERE Person_ID IN (" + placeholders + ")", parameters);
                foreach (var row in rows)
                {
                    var info = new PersonInfo();
                    info.PersonId = ReportUtil.Int(ReportUtil.Val(row, "personId"));
                    info.PersonNo = ReportUtil.Text(ReportUtil.Val(row, "personNo"));
                    info.PersonName = ReportUtil.Text(ReportUtil.Val(row, "personName"));
                    info.CardNo = ReportUtil.Text(ReportUtil.Val(row, "cardNo"));
                    map[info.PersonId] = info;
                }
            }
            catch
            {
                // 人员表结构差异时明细不补人员信息，不影响流水展示
            }
            return map;
        }

        /* ================= 五、人员花名册（第八章） ================= */

        public static ReportPayload Roster(SqlSession db, ReportScope scope, ReportQuery query)
        {
            var payload = new ReportPayload("card.report.roster", "人员花名册");
            var extras = ReportScope.SplitList(query.ViewColumns);
            var wantCert = extras.Any(item => item.Equals("cert", StringComparison.OrdinalIgnoreCase));
            var wantMobile = extras.Any(item => item.Equals("mobile", StringComparison.OrdinalIgnoreCase));
            var wantState = extras.Any(item => item.Equals("state", StringComparison.OrdinalIgnoreCase));
            var wantOpenDate = extras.Any(item => item.Equals("openDate", StringComparison.OrdinalIgnoreCase));
            var wantValidDate = extras.Any(item => item.Equals("validDate", StringComparison.OrdinalIgnoreCase));
            var hasQrColumn = ColumnExists(db, "dbo.ST_PersonPhoto", "img_qr_code");

            payload.Columns.Add(ReportCol.C("cardNo", "卡号", "string", 120));
            payload.Columns.Add(ReportCol.C("personNo", "人员编号", "string", 110));
            payload.Columns.Add(ReportCol.C("personName", "姓名", "string", 100));
            payload.Columns.Add(ReportCol.C("deptNo", "部门编号", "string", 110));
            payload.Columns.Add(ReportCol.C("deptName", "部门名称", "string", 150));
            payload.Columns.Add(ReportCol.C("isDel", "注销标记", "string", 100));
            payload.Columns.Add(ReportCol.C("qr", "照片二维码", "string", 110));
            if (wantState) payload.Columns.Add(ReportCol.C("cardState", "卡状态", "state", 90));
            if (wantOpenDate) payload.Columns.Add(ReportCol.C("openDate", "开户日期", "string", 120));
            if (wantValidDate) payload.Columns.Add(ReportCol.C("validDate", "有效期", "string", 120));
            if (wantCert) payload.Columns.Add(ReportCol.C("certCode", "证件号码", "string", 180));
            if (wantMobile) payload.Columns.Add(ReportCol.C("mobile", "手机号", "string", 130));

            var where = new StringBuilder(" WHERE 1 = 1");
            where.Append(scope.DeletedFilter(query.IncludeDeleted));
            where.Append(scope.Filter);
            var parameters = new List<SqlParameter>(scope.Parameters);
            if (query.OnlyWithCard)
            {
                where.Append(" AND ISNULL(p.Card_No, '') <> ''");
            }
            if (!string.IsNullOrWhiteSpace(query.Keyword))
            {
                where.Append(" AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + query.Keyword.Trim() + "%"));
            }

            var joins = new StringBuilder(@"
  FROM dbo.ST_Person p
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_PersonPhoto pp ON pp.Person_ID = p.Person_ID");

            var select = new StringBuilder(@"
SELECT p.Card_No AS cardNo, p.Person_No AS personNo, p.Person_Name AS personName,
       d.Dept_No AS deptNo, d.Dept_Name AS deptName, ISNULL(p.Is_Del, 0) AS isDel,
       p.Person_ID AS personId, ISNULL(c.Card_State, 0) AS cardState, c.Card_NewDate AS openDate,
       c.Card_ValidDate AS validDate");
            if (wantCert) select.Append(", p.Cert_Code AS certCode");
            if (wantMobile) select.Append(", p.mobile AS mobile");
            select.Append(hasQrColumn
                ? ", CASE WHEN pp.img_qr_code IS NULL THEN 0 ELSE 1 END AS hasQr"
                : ", 0 AS hasQr");
            // 注意：select 只拼列清单，FROM 统一由 joins 提供。
            // 若把 joins 拼进 select，后面再追加 ", ROW_NUMBER() OVER (...)"，
            // 逗号会被当成 FROM 列表的下一个表，紧接 OVER 即报「关键字 'OVER' 附近有语法错误」。

            var total = db.ScalarInt("SELECT COUNT(1)" + joins + where, parameters.ToArray());
            parameters.Add(SqlSession.P("@offset", Math.Max(0, (query.Page - 1) * query.PageSize)));
            parameters.Add(SqlSession.P("@size", query.PageSize));

            var rows = db.QueryRows(
                "SELECT * FROM (" + select + ", ROW_NUMBER() OVER (ORDER BY d.Dept_No, p.Person_No) AS __rn" + joins +
                where + ") t WHERE t.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

            foreach (var row in rows)
            {
                row.Remove("__rn");
                row["qr"] = Convert.ToInt32(row["hasQr"] ?? 0) == 1 ? "已生成" : "未生成";
                row["isDel"] = Convert.ToInt32(row["isDel"] ?? 0) == 1 ? "已注销" : "在册";
                row["openDate"] = row["openDate"] is DateTime
                    ? ((DateTime)row["openDate"]).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;
                row["validDate"] = row["validDate"] is DateTime
                    ? ((DateTime)row["validDate"]).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;
            }

            payload.Rows = rows;
            payload.Total = total;
            payload.Page = query.Page;
            payload.PageSize = query.PageSize;
            payload.AsOf = ReportUtil.DateText(DateTime.Today);
            payload.Notes.Add("排序固定为 Dept_No、Person_No，与 CS 一致；不按姓名排序，避免中文排序规则差异。");
            payload.Notes.Add("二维码为照片二维码（ST_PersonPhoto.img_qr_code），不是人脸照片；本报表只读，不提供补生成。");
            if (!hasQrColumn)
                payload.Notes.Add("现场库 ST_PersonPhoto 没有 img_qr_code 字段（CS 花名册首次打开时会自动补建），二维码列统一显示未生成。");
            return payload;
        }

        public static byte[] RosterQr(SqlSession db, int personId)
        {
            if (!ColumnExists(db, "dbo.ST_PersonPhoto", "img_qr_code")) return null;
            var value = db.Scalar("SELECT img_qr_code FROM dbo.ST_PersonPhoto WHERE Person_ID = @id",
                SqlSession.P("@id", personId));
            return value as byte[];
        }

        private static bool ColumnExists(SqlSession db, string table, string column)
        {
            try
            {
                return db.ScalarInt("SELECT CASE WHEN COL_LENGTH(@t, @c) IS NULL THEN 0 ELSE 1 END",
                    SqlSession.P("@t", table), SqlSession.P("@c", column)) == 1;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>资金明细扫描行数超限（40908）。</summary>
    public sealed class ReportScanLimitException : Exception
    {
        public ReportScanLimitException(string message) : base(message) { }
    }
}

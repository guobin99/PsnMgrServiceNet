using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 卡务中心 - 结算与报表（与 NetCore 版同名同签名、同路由、同权限码）。
    /// 报表只读，统计优先走 CS 存储过程，导出为 xlsx。
    /// 数据权限统一走 ST_DeptRight（Check_State = 0），管理员不受限；无授权返回空结果。
    /// </summary>
    [RoutePrefix("api/card/reports")]
    public class BsReportsController : ApiController
    {
        private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        /// <summary>资金明细分页/合计时，每张流水表最多扫描的行数。</summary>
        private const int FundDetailMaxScan = 20000;

        /// <summary>把 HTTP 状态码与业务码包成统一失败响应，保持与 NetCore 版调用点一致。</summary>
        private static IHttpActionResult Fail(int status, string code, string message)
        {
            return BsApi.Fail((HttpStatusCode)status, code, message);
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private bool Can(string code)
        {
            return BsPermission.Has(BsIdentity.UserNo(User), code);
        }

        private IHttpActionResult Xlsx(byte[] bytes, string fileName)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(XlsxContentType);
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.FileName = "report.xlsx";
            disposition.FileNameStar = fileName;
            content.Headers.ContentDisposition = disposition;
            return ResponseMessage(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        /* ===================== 一、会计出纳报表 ===================== */

        /// <summary>GET api/card/reports/cashier：收支汇总 + 押金卡费。</summary>
        [HttpGet]
        [Route("cashier")]
        [BsRequire("card:report:cashier")]
        public IHttpActionResult Cashier(DateTime? from = null, DateTime? to = null, string deptNos = null,
            bool includeDeleted = false, bool subsidyAsCash = false)
        {
            using (var db = SqlAccess.Open())
            {
                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var userNo = BsIdentity.UserNo(User) ?? string.Empty;
                var scope = ReportScope.Load(db, userNo, deptNos);
                if (scope.Empty) return BsApi.Ok(EmptyCashier(start, end), "未配置部门权限，已返回空结果");

                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.st_pd_AccountRep', 'P') IS NULL THEN 0 ELSE 1 END") == 0)
                    return Fail(404, "40411", "报表存储过程未安装：st_pd_AccountRep");
                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.st_pd_CardForegiftCharge', 'P') IS NULL THEN 0 ELSE 1 END") == 0)
                    return Fail(404, "40411", "报表存储过程未安装：st_pd_CardForegiftCharge");

                var summary = LoadAccountRep(db, userNo, start, end);
                var foregift = db.Query<ForegiftRow>(
                    "EXEC dbo.st_pd_CardForegiftCharge @UserNo, @b, @e",
                    SqlSession.P("@UserNo", userNo),
                    SqlSession.P("@b", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    SqlSession.P("@e", end.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

                decimal opening, closing;
                BalanceEdge(db, scope, includeDeleted, out opening, out closing);

                var income = summary.Supply_Fund + (subsidyAsCash ? summary.Subsidy_Fund : 0m);
                var expense = summary.Take_Fund + summary.Back_Fund;
                var net = income - expense;
                var openingBalance = closing - net;

                var rows = new List<Dictionary<string, object>>
                {
                    CashierRow("充值", summary.Supply_Count, summary.Supply_Fund, "收"),
                    CashierRow("取款", summary.Take_Count, summary.Take_Fund, "付"),
                    CashierRow("补贴发放", summary.Subsidy_Count, summary.Subsidy_Fund, subsidyAsCash ? "收" : "不计现金"),
                    CashierRow("销户退款", summary.Back_Count, summary.Back_Fund, "付"),
                    CashierRow("换卡工本费", summary.Alter_Count, summary.Alter_Fee, "付"),
                    CashierRow("消费扣款", summary.AllConsumeCount, summary.AllConsumeMoney, "不计现金"),
                    CashierRow("转账划转", summary.Transfer_Count, summary.Transfer_Fund, "内部"),
                };
                var totalAmount = rows.Sum(r => ToDecimal(r["amount"]));
                foreach (var row in rows)
                {
                    var amount = ToDecimal(row["amount"]);
                    row["ratio"] = totalAmount == 0
                        ? "0.00%"
                        : (amount / totalAmount * 100m).ToString("0.00", CultureInfo.InvariantCulture) + "%";
                }

                var table = new ReportResult
                {
                    columns = CashierColumns(),
                    rows = rows,
                    summary = new Dictionary<string, object>
                    {
                        { "count", rows.Sum(r => Convert.ToInt32(r["count"] ?? 0)) },
                        { "amount", ReportText.Money(totalAmount) },
                    },
                    paging = new ReportPaging { page = 1, pageSize = rows.Count, total = rows.Count },
                };

                var foregiftRows = foregift.Select(f => new Dictionary<string, object>
                {
                    { "typeNo", f.Type_No },
                    { "typeName", f.Type_Name },
                    { "foregiftShould", ReportText.Money(f.Card_Foregift) },
                    { "chargeShould", ReportText.Money(f.Card_Charge) },
                    { "alterFee", ReportText.Money(f.Alter_Fee) },
                    { "foregiftActual", ReportText.Money(ActualForegift(db, f.Type_No, "foregift")) },
                    { "chargeActual", ReportText.Money(ActualForegift(db, f.Type_No, "charge")) },
                }).ToList();

                var foregiftTable = new ReportResult
                {
                    columns = ForegiftColumns(),
                    rows = foregiftRows,
                    summary = new Dictionary<string, object>
                    {
                        { "foregiftShould", ReportText.Money(foregift.Sum(f => f.Card_Foregift)) },
                        { "foregiftActual", ReportText.Money(foregiftRows.Sum(r => ToDecimal(r["foregiftActual"]))) },
                        { "chargeShould", ReportText.Money(foregift.Sum(f => f.Card_Charge)) },
                        { "chargeActual", ReportText.Money(foregiftRows.Sum(r => ToDecimal(r["chargeActual"]))) },
                        { "alterFee", ReportText.Money(foregift.Sum(f => f.Alter_Fee)) },
                    },
                    paging = new ReportPaging { page = 1, pageSize = foregiftRows.Count, total = foregiftRows.Count },
                };

                return BsApi.Ok(new
                {
                    from = start.ToString("yyyy-MM-dd"),
                    to = end.AddDays(-1).ToString("yyyy-MM-dd"),
                    cards = new
                    {
                        opening = ReportText.Money(openingBalance),
                        income = ReportText.Money(income),
                        expense = ReportText.Money(expense),
                        closing = ReportText.Money(closing),
                        net = ReportText.Money(net),
                    },
                    subsidyAsCash = subsidyAsCash,
                    table = table,
                    foregift = foregiftTable,
                    scope = new { all = scope.All, deptCount = scope.DeptNos.Count },
                });
            }
        }

        /// <summary>GET api/card/reports/cashier/voucher-text：把收支汇总拼成凭证摘要。</summary>
        [HttpGet]
        [Route("cashier/voucher-text")]
        [BsRequire("card:report:cashier")]
        public IHttpActionResult VoucherText(DateTime? from = null, DateTime? to = null, bool subsidyAsCash = false)
        {
            using (var db = SqlAccess.Open())
            {
                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var userNo = BsIdentity.UserNo(User) ?? string.Empty;
                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.st_pd_AccountRep', 'P') IS NULL THEN 0 ELSE 1 END") == 0)
                    return Fail(404, "40411", "报表存储过程未安装：st_pd_AccountRep");

                var summary = LoadAccountRep(db, userNo, start, end);
                var income = summary.Supply_Fund + (subsidyAsCash ? summary.Subsidy_Fund : 0m);
                var expense = summary.Take_Fund + summary.Back_Fund;

                var sb = new StringBuilder();
                sb.Append("记账期间：").Append(start.ToString("yyyy-MM-dd")).Append(" 至 ")
                  .Append(end.AddDays(-1).ToString("yyyy-MM-dd")).Append("；");
                sb.Append("充值 ").Append(ReportText.Money(summary.Supply_Fund)).Append(" 元（").Append(summary.Supply_Count).Append(" 笔）；");
                sb.Append("取款 ").Append(ReportText.Money(summary.Take_Fund)).Append(" 元（").Append(summary.Take_Count).Append(" 笔）；");
                sb.Append("补贴 ").Append(ReportText.Money(summary.Subsidy_Fund)).Append(" 元（").Append(summary.Subsidy_Count).Append(" 笔）；");
                sb.Append("销户退款 ").Append(ReportText.Money(summary.Back_Fund)).Append(" 元（").Append(summary.Back_Count).Append(" 笔）；");
                sb.Append("换卡工本费 ").Append(ReportText.Money(summary.Alter_Fee)).Append(" 元（").Append(summary.Alter_Count).Append(" 笔）；");
                sb.Append("转账划转 ").Append(ReportText.Money(summary.Transfer_Fund)).Append(" 元（").Append(summary.Transfer_Count).Append(" 笔）；");
                sb.Append("本期收入 ").Append(ReportText.Money(income)).Append(" 元，本期支出 ").Append(ReportText.Money(expense)).Append(" 元，");
                sb.Append("现金净额 ").Append(ReportText.Money(income - expense)).Append(" 元。");
                if (!subsidyAsCash) sb.Append("（补贴未计入现金）");

                ConfigAudit.Write("report", "voucherText", "cashier", null, null,
                    new { from = start.ToString("yyyy-MM-dd"), to = end.AddDays(-1).ToString("yyyy-MM-dd") });
                return BsApi.Ok(new { text = sb.ToString() });
            }
        }

        /// <summary>GET api/card/reports/cashier/export：导出收支汇总（xlsx）。</summary>
        [HttpGet]
        [Route("cashier/export")]
        [BsRequire("card:report:cashier:export")]
        public IHttpActionResult ExportCashier(DateTime? from = null, DateTime? to = null, string deptNos = null,
            bool includeDeleted = false, bool subsidyAsCash = false)
        {
            using (var db = SqlAccess.Open())
            {
                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var userNo = BsIdentity.UserNo(User) ?? string.Empty;
                var scope = ReportScope.Load(db, userNo, deptNos);
                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.st_pd_AccountRep', 'P') IS NULL THEN 0 ELSE 1 END") == 0)
                    return Fail(404, "40411", "报表存储过程未安装：st_pd_AccountRep");

                var summary = LoadAccountRep(db, userNo, start, end);
                var foregift = db.Query<ForegiftRow>(
                    "EXEC dbo.st_pd_CardForegiftCharge @UserNo, @b, @e",
                    SqlSession.P("@UserNo", userNo),
                    SqlSession.P("@b", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    SqlSession.P("@e", end.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

                decimal opening, closing;
                BalanceEdge(db, scope, includeDeleted, out opening, out closing);
                var income = summary.Supply_Fund + (subsidyAsCash ? summary.Subsidy_Fund : 0m);
                var expense = summary.Take_Fund + summary.Back_Fund;
                var openingBalance = closing - (income - expense);

                var columns = CashierColumns();
                var rows = new List<Dictionary<string, object>>
                {
                    CashierRow("充值", summary.Supply_Count, summary.Supply_Fund, "收"),
                    CashierRow("取款", summary.Take_Count, summary.Take_Fund, "付"),
                    CashierRow("补贴发放", summary.Subsidy_Count, summary.Subsidy_Fund, subsidyAsCash ? "收" : "不计现金"),
                    CashierRow("销户退款", summary.Back_Count, summary.Back_Fund, "付"),
                    CashierRow("换卡工本费", summary.Alter_Count, summary.Alter_Fee, "付"),
                    CashierRow("消费扣款", summary.AllConsumeCount, summary.AllConsumeMoney, "不计现金"),
                    CashierRow("转账划转", summary.Transfer_Count, summary.Transfer_Fund, "内部"),
                };
                foreach (var f in foregift)
                {
                    var label = f.Type_Name ?? f.Type_No ?? "-";
                    rows.Add(CashierRow("押金(" + label + ")", null, f.Card_Foregift, "应收"));
                    rows.Add(CashierRow("卡费(" + label + ")", null, f.Card_Charge, "应收"));
                }

                var totalAmount = rows.Sum(r => ToDecimal(r["amount"]));
                var condition = string.Format(CultureInfo.InvariantCulture,
                    "期间 {0:yyyy-MM-dd} 至 {1:yyyy-MM-dd}；期初 {2}；本期收入 {3}；本期支出 {4}；期末 {5}",
                    start, end.AddDays(-1), ReportText.Money(openingBalance), ReportText.Money(income),
                    ReportText.Money(expense), ReportText.Money(closing));
                var bytes = SimpleXlsx.Build("会计出纳报表", "会计出纳报表", condition, columns, rows,
                    new Dictionary<string, object>
                    {
                        { "count", rows.Sum(r => Convert.ToInt32(r["count"] ?? 0)) },
                        { "amount", ReportText.Money(totalAmount) },
                    });

                ConfigAudit.Write("report", "export", "cashier", null, null, new { rows = rows.Count });
                return Xlsx(bytes, ExportName("会计出纳报表", start, end));
            }
        }

        /* ===================== 二、账户余额表 ===================== */

        /// <summary>GET api/card/reports/balance/summary：部门汇总。</summary>
        [HttpGet]
        [Route("balance/summary")]
        [BsRequire("card:report:balance")]
        public IHttpActionResult BalanceSummary(DateTime? asOf = null, string deptNos = null,
            bool includeDeleted = false, string viewColumns = null)
        {
            using (var db = SqlAccess.Open())
            {
                var date = (asOf ?? DateTime.Today).Date;
                if (date > DateTime.Today) return Fail(422, "42211", "截止日期不能晚于今天");

                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return BsApi.Ok(EmptyResult(BalanceSummaryColumns()), "未配置部门权限，已返回空结果");

                var extras = ParseViewColumns(viewColumns);
                var rows = BalanceSummaryRows(db, scope, date, includeDeleted);
                var columns = BalanceSummaryColumns();
                if (extras.Contains("small")) columns.Add(ReportColumn.Of("smallBalance", "小账户余额", "money", 130));
                if (extras.Contains("subsidy")) columns.Add(ReportColumn.Of("subsidyBalance", "补贴余额", "money", 130));

                var source = "realtime";
                string warning = null;
                if (date < DateTime.Today)
                {
                    var period = date.ToString("yyyy-MM");
                    var snapshot = SnapshotRows(db, period, scope);
                    if (snapshot != null && snapshot.Count > 0)
                    {
                        rows = snapshot;
                        source = "snapshot";
                    }
                    else
                    {
                        source = "estimate";
                        warning = "未找到 " + period + " 的余额快照，已按当前余额实时推算";
                    }
                }

                var table = new ReportResult
                {
                    columns = columns,
                    rows = rows,
                    summary = new Dictionary<string, object>
                    {
                        { "personCount", rows.Sum(r => Convert.ToInt32(r["personCount"] ?? 0)) },
                        { "cardBalance", ReportText.Money(rows.Sum(r => ToDecimal(r["cardBalance"]))) },
                        { "smallBalance", ReportText.Money(rows.Sum(r => ToDecimal(r["smallBalance"]))) },
                        { "subsidyBalance", ReportText.Money(rows.Sum(r => ToDecimal(r["subsidyBalance"]))) },
                    },
                    paging = new ReportPaging { page = 1, pageSize = rows.Count, total = rows.Count },
                };
                return BsApi.Ok(new { asOf = date.ToString("yyyy-MM-dd"), source = source, table = table, warning = warning });
            }
        }

        /// <summary>GET api/card/reports/balance/detail：人员明细。</summary>
        [HttpGet]
        [Route("balance/detail")]
        [BsRequire("card:report:balance")]
        public IHttpActionResult BalanceDetail(DateTime? asOf = null, string deptNos = null,
            bool includeDeleted = false, string viewColumns = null, int page = 1, int pageSize = 50)
        {
            page = Math.Max(1, page);
            pageSize = Clamp(pageSize <= 0 ? 50 : pageSize, 1, 500);

            using (var db = SqlAccess.Open())
            {
                var date = (asOf ?? DateTime.Today).Date;
                if (date > DateTime.Today) return Fail(422, "42211", "截止日期不能晚于今天");

                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return BsApi.Ok(EmptyResult(BalanceDetailColumns()));

                var parameters = new List<SqlParameter>();
                var where = BuildPersonWhere(scope, includeDeleted, null, parameters);
                var total = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_Person P JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID WHERE " + where,
                    parameters.ToArray());

                var paged = new List<SqlParameter>(parameters)
                {
                    SqlSession.P("@skip", (page - 1) * pageSize),
                    SqlSession.P("@take", pageSize),
                };
                var rows = db.Query<BalanceDetailRow>(
                    @"SELECT P.Person_No, P.Person_Name, D.Dept_No, D.Dept_Name, P.Card_No,
                             ISNULL(C.Card_Balance, 0) AS Card_Balance, ISNULL(C.Card_SmallBalance, 0) AS Small_Balance,
                             ISNULL(C.Subsidy_Fund, 0) AS Subsidy_Fund, ISNULL(C.Card_State, 0) AS Card_State,
                             P.Person_ID
                        FROM dbo.ST_Person P
                        JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                        LEFT JOIN dbo.ST_Card C ON C.Person_ID = P.Person_ID
                       WHERE " + where + @"
                       ORDER BY D.Dept_No, P.Person_No
                       OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", paged.ToArray());

                var extras = ParseViewColumns(viewColumns);
                var columns = BalanceDetailColumns();
                if (extras.Contains("small")) columns.Add(ReportColumn.Of("smallBalance", "小账户余额", "money", 130));
                if (extras.Contains("subsidy")) columns.Add(ReportColumn.Of("subsidyBalance", "补贴余额", "money", 130));
                if (extras.Contains("state")) columns.Add(ReportColumn.Of("cardState", "卡状态", "state", 100));
                if (extras.Contains("ending")) columns.Add(ReportColumn.Of("endingBalance", "期末余额", "money", 130));

                var needEnding = extras.Contains("ending") && date < DateTime.Today;
                var resultRows = rows.Select(r =>
                {
                    var item = new Dictionary<string, object>
                    {
                        { "deptNo", r.Dept_No },
                        { "deptName", r.Dept_Name },
                        { "personNo", r.Person_No },
                        { "personName", r.Person_Name },
                        { "cardNo", r.Card_No },
                        { "cardBalance", ReportText.Money(r.Card_Balance) },
                        { "smallBalance", ReportText.Money(r.Small_Balance) },
                        { "subsidyBalance", ReportText.Money(r.Subsidy_Fund) },
                        { "cardState", r.Card_State },
                        { "endingBalance", ReportText.Money(needEnding ? EndingBalance(db, r) : r.Card_Balance) },
                    };
                    return item;
                }).ToList();

                var pageSum = resultRows.Sum(r => ToDecimal(r["cardBalance"]));
                var allSum = db.Scalar(
                    @"SELECT ISNULL(SUM(ISNULL(C.Card_Balance, 0)), 0)
                        FROM dbo.ST_Person P
                        JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                        LEFT JOIN dbo.ST_Card C ON C.Person_ID = P.Person_ID
                       WHERE " + where, parameters.ToArray());

                var table = new ReportResult
                {
                    columns = columns,
                    rows = resultRows,
                    summary = new Dictionary<string, object>
                    {
                        { "cardBalance", ReportText.Money(pageSum) },
                        { "allBalance", ReportText.Money(ToDecimal(allSum)) },
                    },
                    paging = new ReportPaging { page = page, pageSize = pageSize, total = total },
                };
                return BsApi.Ok(new
                {
                    asOf = date.ToString("yyyy-MM-dd"),
                    source = date < DateTime.Today ? "estimate" : "realtime",
                    table = table,
                });
            }
        }

        /// <summary>GET api/card/reports/balance/export：余额表导出（部门汇总）。</summary>
        [HttpGet]
        [Route("balance/export")]
        [BsRequire("card:report:balance:export")]
        public IHttpActionResult ExportBalance(DateTime? asOf = null, string deptNos = null,
            bool includeDeleted = false, string viewColumns = null)
        {
            using (var db = SqlAccess.Open())
            {
                var date = (asOf ?? DateTime.Today).Date;
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                var rows = scope.Empty
                    ? new List<Dictionary<string, object>>()
                    : BalanceSummaryRows(db, scope, date, includeDeleted);

                var condition = string.Format(CultureInfo.InvariantCulture, "截止日期 {0:yyyy-MM-dd}；合计人数 {1}",
                    date, rows.Sum(r => Convert.ToInt32(r["personCount"] ?? 0)));
                var bytes = SimpleXlsx.Build("账户余额表", "账户余额表（部门汇总）", condition,
                    BalanceSummaryColumns(), rows,
                    new Dictionary<string, object>
                    {
                        { "personCount", rows.Sum(r => Convert.ToInt32(r["personCount"] ?? 0)) },
                        { "cardBalance", ReportText.Money(rows.Sum(r => ToDecimal(r["cardBalance"]))) },
                    });
                ConfigAudit.Write("report", "export", "balance", null, null, new { rows = rows.Count });
                return Xlsx(bytes, ExportName("账户余额表", date, date.AddDays(1)));
            }
        }

        /* ===================== 三、卡状态统计表 ===================== */

        /// <summary>GET api/card/reports/card-state：状态统计（部门口径 + 部门×帐户类别矩阵）。</summary>
        [HttpGet]
        [Route("card-state")]
        [BsRequire("card:report:cardState")]
        public IHttpActionResult CardState(DateTime? statDate = null, string deptNos = null, string typeNos = null,
            string source = "realtime", bool compare = false)
        {
            using (var db = SqlAccess.Open())
            {
                var date = (statDate ?? DateTime.Today).Date;
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty)
                    return BsApi.Ok(new
                    {
                        source = source,
                        table = EmptyResult(CardStateColumns()),
                        matrix = EmptyResult(MatrixColumns()),
                        total = 0,
                    }, "未配置部门权限，已返回空结果");

                var warn = SysConfigStore.GetDecimal(db, "Report.LossRate.Warn", 0.05m);

                if (string.Equals(source, "daily", StringComparison.OrdinalIgnoreCase))
                {
                    if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.ST_EveryDayCard', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
                        return BsApi.Ok(new
                        {
                            source = "daily",
                            table = EmptyResult(CardStateColumns()),
                            matrix = EmptyResult(MatrixColumns()),
                            total = 0,
                            warning = "该日未生成日报（ST_EveryDayCard 不存在）",
                        });

                    var daily = DailyStateRows(db, scope, date, typeNos);
                    if (daily.Count == 0)
                        return BsApi.Ok(new
                        {
                            source = "daily",
                            table = EmptyResult(CardStateColumns()),
                            matrix = EmptyResult(MatrixColumns()),
                            total = 0,
                            warning = "该日未生成日报",
                        });

                    return BsApi.Ok(new
                    {
                        source = "daily",
                        table = BuildStateTable(daily, warn),
                        matrix = EmptyResult(MatrixColumns()),
                        total = daily.Sum(d => d.normal + d.loss + d.frozen),
                        warning = (string)null,
                    });
                }

                var byDept = StateRows(db, scope, typeNos);
                var matrix = MatrixRows(db, scope, typeNos);
                var totalCount = byDept.Sum(d => d.normal + d.loss + d.frozen);
                decimal? compareValue = compare ? CompareLastMonth(db, scope, typeNos) : (decimal?)null;

                return BsApi.Ok(new
                {
                    source = "realtime",
                    statDate = date.ToString("yyyy-MM-dd"),
                    table = BuildStateTable(byDept, warn),
                    matrix = BuildMatrixTable(matrix),
                    total = totalCount,
                    compare = compareValue.HasValue
                        ? new
                        {
                            lastMonth = compareValue.Value.ToString("0"),
                            delta = (totalCount - compareValue.Value).ToString("0"),
                        }
                        : null,
                    warning = (string)null,
                });
            }
        }

        /// <summary>GET api/card/reports/card-state/trend：近 N 个月总卡数与挂失数。</summary>
        [HttpGet]
        [Route("card-state/trend")]
        [BsRequire("card:report:cardState")]
        public IHttpActionResult CardStateTrend(int months = 12, string deptNos = null)
        {
            months = Clamp(months, 3, 24);
            using (var db = SqlAccess.Open())
            {
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return BsApi.Ok(new { months = months, items = new List<object>() });

                var start = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-(months - 1));
                var parameters = new List<SqlParameter> { SqlSession.P("@start", start) };
                var scopeSql = scope.Filter("D", parameters);
                var rows = db.Query<TrendRow>(
                    @"SELECT CONVERT(CHAR(7), C.Update_Time, 120) AS Period,
                             COUNT(1) AS Total,
                             SUM(CASE WHEN C.Card_State = 1 THEN 1 ELSE 0 END) AS LossCount
                        FROM dbo.ST_Card C
                        JOIN dbo.ST_Person P ON P.Person_ID = C.Person_ID AND ISNULL(P.Is_Del, 0) = 0
                        JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                       WHERE ISNULL(C.Update_Time, C.Card_NewDate) >= @start" + scopeSql + @"
                       GROUP BY CONVERT(CHAR(7), C.Update_Time, 120)
                       ORDER BY Period", parameters.ToArray());

                var items = new List<object>();
                for (var i = 0; i < months; i++)
                {
                    var period = start.AddMonths(i).ToString("yyyy-MM");
                    var hit = rows.FirstOrDefault(r => string.Equals(r.Period, period, StringComparison.Ordinal));
                    items.Add(new
                    {
                        period = period,
                        total = hit == null ? 0 : hit.Total,
                        loss = hit == null ? 0 : hit.LossCount,
                    });
                }
                return BsApi.Ok(new { months = months, items = items });
            }
        }

        /// <summary>GET api/card/reports/card-state/export</summary>
        [HttpGet]
        [Route("card-state/export")]
        [BsRequire("card:report:cardState:export")]
        public IHttpActionResult ExportCardState(DateTime? statDate = null, string deptNos = null, string typeNos = null)
        {
            using (var db = SqlAccess.Open())
            {
                var date = (statDate ?? DateTime.Today).Date;
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                var rows = scope.Empty ? new List<StateRow>() : StateRows(db, scope, typeNos);
                var table = BuildStateTable(rows, SysConfigStore.GetDecimal(db, "Report.LossRate.Warn", 0.05m));
                var bytes = SimpleXlsx.Build("卡状态统计表", "卡状态统计表",
                    string.Format(CultureInfo.InvariantCulture, "统计日期 {0:yyyy-MM-dd}", date),
                    table.columns, table.rows, table.summary);
                ConfigAudit.Write("report", "export", "cardState", null, null, new { rows = rows.Count });
                return Xlsx(bytes, ExportName("卡状态统计表", date, date));
            }
        }

        /* ===================== 四、资金明细报表 ===================== */

        /// <summary>GET api/card/reports/fund-detail：七类流水合并明细。</summary>
        [HttpGet]
        [Route("fund-detail")]
        [BsRequire("card:report:fundDetail")]
        public IHttpActionResult FundDetail(DateTime? from = null, DateTime? to = null, string types = null,
            string deptNos = null, string keyword = null, string direction = null, int page = 1, int pageSize = 50)
        {
            page = Math.Max(1, page);
            using (var db = SqlAccess.Open())
            {
                var maxPageSize = SysConfigStore.GetInt("Report.FundDetail.MaxPageSize", 200);
                pageSize = Clamp(pageSize <= 0 ? 50 : pageSize, 1, Math.Max(20, maxPageSize));

                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return BsApi.Ok(EmptyResult(FundDetailColumns()), "未配置部门权限，已返回空结果");

                var wanted = ParseTypes(types);
                var all = QueryFundDetail(db, scope, start, end, wanted, keyword, direction, FundDetailMaxScan);
                var total = all.Count;
                if ((long)(page - 1) * pageSize >= total && total > 0)
                    return Fail(409, "40930", "页码超出范围（共 " + total + " 条），请缩小时间范围后重新查询");

                var rows = all.Skip((page - 1) * pageSize).Take(pageSize).Select(FundRowView).ToList();
                var summary = FundSummary(all);

                return BsApi.Ok(new
                {
                    from = start.ToString("yyyy-MM-dd"),
                    to = end.AddDays(-1).ToString("yyyy-MM-dd"),
                    directions = summary,
                    table = new ReportResult
                    {
                        columns = FundDetailColumns(),
                        rows = rows,
                        summary = new Dictionary<string, object>
                        {
                            { "in", summary.In },
                            { "out", summary.Out },
                            { "net", summary.Net },
                            { "count", total },
                        },
                        paging = new ReportPaging { page = page, pageSize = pageSize, total = total },
                    },
                });
            }
        }

        /// <summary>GET api/card/reports/fund-detail/summary：合计。</summary>
        [HttpGet]
        [Route("fund-detail/summary")]
        [BsRequire("card:report:fundDetail")]
        public IHttpActionResult FundDetailSummary(DateTime? from = null, DateTime? to = null, string types = null,
            string deptNos = null, string keyword = null, string direction = null)
        {
            using (var db = SqlAccess.Open())
            {
                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return BsApi.Ok(new FundSummaryResult());

                var all = QueryFundDetail(db, scope, start, end, ParseTypes(types), keyword, direction, FundDetailMaxScan);
                return BsApi.Ok(FundSummary(all));
            }
        }

        /// <summary>GET api/card/reports/fund-detail/export</summary>
        [HttpGet]
        [Route("fund-detail/export")]
        [BsRequire("card:report:fundDetail:export")]
        public IHttpActionResult ExportFundDetail(DateTime? from = null, DateTime? to = null, string types = null,
            string deptNos = null, string keyword = null, string direction = null)
        {
            using (var db = SqlAccess.Open())
            {
                int maxDays = SysConfigStore.GetInt("Report.MaxSpanDays", 366);
                DateTime start, end;
                var rangeError = ReportRange.Normalize(from, to, maxDays, out start, out end);
                if (rangeError != null) return Fail(409, "40929", rangeError);

                var maxRows = SysConfigStore.GetInt("Report.ExportMaxRows", 50000);
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), deptNos);
                if (scope.Empty) return Fail(403, "42212", "未配置部门权限，无法导出");

                var wanted = ParseTypes(types);
                // 每源多取 1 行用于判定是否超上限
                var all = QueryFundDetail(db, scope, start, end, wanted, keyword, direction,
                    Math.Min(maxRows + 1, FundDetailMaxScan));
                var total = all.Count;
                if (total > maxRows)
                    return Fail(409, "40930", "导出行数 " + total + " 超过上限 " + maxRows + "，请缩小时间范围");

                var rows = all.Select(FundRowView).ToList();
                var summary = FundSummary(all);
                var condition = string.Format(CultureInfo.InvariantCulture,
                    "期间 {0:yyyy-MM-dd} 至 {1:yyyy-MM-dd}；入 {2}；出 {3}；净额 {4}；笔数 {5}",
                    start, end.AddDays(-1), summary.In, summary.Out, summary.Net, total);

                var bytes = SimpleXlsx.Build("资金明细报表", "资金明细报表", condition,
                    FundDetailColumns(), rows,
                    new Dictionary<string, object> { { "amount", summary.Net }, { "opType", "净额" } });

                ConfigAudit.Write("report", "export", "fundDetail", null, null, new { rows = rows.Count });
                return Xlsx(bytes, ExportName("资金明细报表", start, end));
            }
        }

        /* ===================== 五、人员花名册 ===================== */

        /// <summary>GET api/card/reports/roster：人员清单（按部门分组）。</summary>
        [HttpGet]
        [Route("roster")]
        [BsRequire("card:report:roster")]
        public IHttpActionResult Roster(string deptNos = null, bool includeDeleted = false, string keyword = null,
            string scopeMode = "dept", int page = 1, int pageSize = 200, bool fullCert = false)
        {
            using (var db = SqlAccess.Open())
            {
                var data = RosterData(db, deptNos, includeDeleted, keyword, scopeMode, page, pageSize, fullCert);
                if (data == null) return BsApi.Ok(EmptyResult(RosterColumns()), "未配置部门权限，已返回空结果");
                return BsApi.Ok(data);
            }
        }

        /// <summary>GET api/card/reports/roster/print：打印数据（一次取全，分页由前端渲染）。</summary>
        [HttpGet]
        [Route("roster/print")]
        [BsRequire("card:report:roster")]
        public IHttpActionResult RosterPrint(string deptNos = null, bool includeDeleted = false, string keyword = null,
            string scopeMode = "dept")
        {
            using (var db = SqlAccess.Open())
            {
                var data = RosterData(db, deptNos, includeDeleted, keyword, scopeMode, 1, 2000, false);
                if (data == null) return BsApi.Ok(EmptyResult(RosterColumns()), "未配置部门权限，已返回空结果");
                ConfigAudit.Write("report", "print", "roster", null, null, null);
                return BsApi.Ok(data);
            }
        }

        /// <summary>GET api/card/reports/roster/export：导出花名册，含完整证件号需隐私码。</summary>
        [HttpGet]
        [Route("roster/export")]
        [BsRequire("card:report:roster:export")]
        public IHttpActionResult ExportRoster(string deptNos = null, bool includeDeleted = false, string keyword = null,
            string scopeMode = "dept", bool fullCert = false)
        {
            using (var db = SqlAccess.Open())
            {
                var scope = ReportScope.Load(db, BsIdentity.UserNo(User), scopeMode == "all" ? null : deptNos);
                if (scope.Empty) return Fail(403, "42212", "未配置部门权限，无法导出");

                var canPrivacy = Can("card:report:roster:privacy");
                var withFull = fullCert && canPrivacy;
                var parameters = new List<SqlParameter>();
                var where = BuildPersonWhere(scope, includeDeleted, keyword, parameters);
                var rows = db.Query<RosterRow>(RosterSelect + " WHERE " + where + " ORDER BY D.Dept_No, P.Person_No",
                    parameters.ToArray());

                var columns = RosterExportColumns();
                var items = rows.Select(r => new Dictionary<string, object>
                {
                    { "deptNo", r.Dept_No },
                    { "deptName", r.Dept_Name },
                    { "personNo", r.Person_No },
                    { "personName", r.Person_Name },
                    { "sex", r.Sex },
                    { "certCode", withFull ? (r.Cert_Code ?? string.Empty) : ReportText.MaskCert(r.Cert_Code) },
                    { "cardNo", r.Card_No },
                    { "typeName", r.Type_Name },
                    { "cardState", string.IsNullOrEmpty(r.Card_No) ? -1 : r.Card_State },
                    { "validDate", ReportText.Date(r.Card_ValidDate) },
                    { "cardBalance", ReportText.Money(r.Card_Balance) },
                }).ToList();

                var condition = string.Format(CultureInfo.InvariantCulture,
                    "导出时间 {0:yyyy-MM-dd HH:mm}；含注销 {1}；证件号 {2}",
                    DateTime.Now, includeDeleted ? "是" : "否", withFull ? "完整" : "掩码");
                var bytes = SimpleXlsx.Build("人员花名册", "人员花名册", condition, columns, items,
                    new Dictionary<string, object>
                    {
                        { "personName", "合计" },
                        { "cardBalance", ReportText.Money(items.Sum(x => ToDecimal(x["cardBalance"]))) },
                    });

                ConfigAudit.Write("report", "export", "roster", null, null, new { rows = items.Count, fullCert = withFull });
                return Xlsx(bytes, ExportName("人员花名册", DateTime.Today, DateTime.Today));
            }
        }

        /* ===================== 六、导出任务 ===================== */

        /// <summary>GET api/card/reports/jobs/{id}：异步导出任务进度。</summary>
        [HttpGet]
        [Route("jobs/{id:int}")]
        [BsRequire("card:report:cashier", "card:report:balance", "card:report:cardState",
            "card:report:fundDetail", "card:report:roster")]
        public IHttpActionResult Job(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var job = ReportJobStore.Find(db, id);
                if (job == null) return Fail(404, "40412", "报表任务不存在或已过期");
                if (job.Create_Time.HasValue && job.Create_Time.Value < DateTime.Now.AddHours(-24))
                    return Fail(404, "40412", "报表任务已过期（保留 24 小时）");

                return BsApi.Ok(new
                {
                    jobId = job.Job_ID,
                    reportCode = job.Report_Code,
                    status = job.Status,
                    progress = job.Progress,
                    rowCount = job.Row_Count,
                    message = job.Message,
                    createTime = ReportText.Time(job.Create_Time),
                    finishTime = ReportText.Time(job.Finish_Time),
                    downloadable = job.Status == 2 && !string.IsNullOrWhiteSpace(job.File_Path)
                                   && System.IO.File.Exists(job.File_Path),
                });
            }
        }

        /// <summary>GET api/card/reports/jobs/{id}/download：下载导出文件。</summary>
        [HttpGet]
        [Route("jobs/{id:int}/download")]
        [BsRequire("card:report:cashier:export", "card:report:balance:export", "card:report:cardState:export",
            "card:report:fundDetail:export", "card:report:roster:export")]
        public IHttpActionResult Download(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var job = ReportJobStore.Find(db, id);
                if (job == null) return Fail(404, "40412", "报表任务不存在或已过期");
                if (job.Create_Time.HasValue && job.Create_Time.Value < DateTime.Now.AddHours(-24))
                    return Fail(404, "40412", "报表任务已过期（保留 24 小时）");
                if (job.Status != 2 || string.IsNullOrWhiteSpace(job.File_Path) || !System.IO.File.Exists(job.File_Path))
                    return Fail(404, "40412", "导出文件不存在或尚未生成");

                var bytes = System.IO.File.ReadAllBytes(job.File_Path);
                var name = System.IO.Path.GetFileName(job.File_Path);
                var index = name.IndexOf('_');
                if (index >= 0 && index + 1 < name.Length) name = name.Substring(index + 1);
                return Xlsx(bytes, name);
            }
        }

        /* ===================== 内部方法 ===================== */

        private sealed class BalanceDetailRow
        {
            public int Person_ID { get; set; }
            public string Person_No { get; set; }
            public string Person_Name { get; set; }
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public string Card_No { get; set; }
            public decimal Card_Balance { get; set; }
            public decimal Small_Balance { get; set; }
            public decimal Subsidy_Fund { get; set; }
            public int Card_State { get; set; }
        }

        private sealed class RosterRow
        {
            public string Person_No { get; set; }
            public string Person_Name { get; set; }
            public string Sex { get; set; }
            public string Cert_Code { get; set; }
            public string Card_No { get; set; }
            public bool? Is_Del { get; set; }
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public int Card_State { get; set; }
            public DateTime? Card_ValidDate { get; set; }
            public decimal Card_Balance { get; set; }
            public string Type_Name { get; set; }
            public string Type_No { get; set; }
        }

        private sealed class StateRow
        {
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public int normal { get; set; }
            public int loss { get; set; }
            public int frozen { get; set; }
        }

        private sealed class MatrixRow
        {
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public string Type_No { get; set; }
            public string Type_Name { get; set; }
            public int normal { get; set; }
            public int loss { get; set; }
            public int frozen { get; set; }
        }

        public sealed class TrendRow
        {
            public string Period { get; set; }
            public int Total { get; set; }
            public int LossCount { get; set; }
        }

        public sealed class FundSummaryResult
        {
            public string In { get; set; }
            public string Out { get; set; }
            public string Net { get; set; }
            public int Count { get; set; }

            public FundSummaryResult()
            {
                In = "0.00";
                Out = "0.00";
                Net = "0.00";
            }
        }

        private sealed class BalanceSummaryRow
        {
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public int Person_Count { get; set; }
            public decimal Card_Balance { get; set; }
            public decimal Small_Balance { get; set; }
            public decimal Subsidy_Fund { get; set; }
        }

        private sealed class SnapshotRow
        {
            public string Dept_No { get; set; }
            public string Dept_Name { get; set; }
            public int Person_Count { get; set; }
            public decimal Card_Balance { get; set; }
            public decimal Small_Balance { get; set; }
            public decimal Subsidy_Balance { get; set; }
        }

        private sealed class FundRow
        {
            public long IdKey { get; set; }
            public string Op_Type { get; set; }
            public DateTime? Op_Time { get; set; }
            public decimal Amount { get; set; }
            public decimal? After_Balance { get; set; }
            public string Person_No { get; set; }
            public string Person_Name { get; set; }
            public string Card_No { get; set; }
            public string Op_User { get; set; }
            public string Remark { get; set; }
            public string Direction { get; set; }
            public string Source_Table { get; set; }

            public FundRow()
            {
                Op_Type = string.Empty;
                Direction = string.Empty;
                Source_Table = string.Empty;
            }
        }

        /// <summary>资金明细投影定义：表、时间列、金额列、余额表达式、卡号表达式、操作员表达式、方向。</summary>
        private sealed class FundSource
        {
            public string Type { get; set; }
            public string Table { get; set; }
            public string TimeColumn { get; set; }
            public string AmountColumn { get; set; }
            public string BalanceExpr { get; set; }
            public string CardNoExpr { get; set; }
            public string OpUserExpr { get; set; }
            public string Direction { get; set; }

            public FundSource()
            {
                Type = string.Empty;
                Table = string.Empty;
                TimeColumn = string.Empty;
                AmountColumn = string.Empty;
                CardNoExpr = "P.Card_No";
                OpUserExpr = "T.User_No";
                Direction = string.Empty;
            }
        }

        private static readonly FundSource[] FundSources =
        {
            new FundSource { Type = "RECHARGE", Table = "dbo.ST_SupplyFund", TimeColumn = "Supply_Date", AmountColumn = "Supply_Fund", BalanceExpr = "T.Card_Balance", Direction = "IN" },
            new FundSource { Type = "TAKE", Table = "dbo.ST_TakeFund", TimeColumn = "Take_Date", AmountColumn = "Take_Fund", BalanceExpr = "T.Card_Balance", Direction = "OUT" },
            new FundSource { Type = "TRANSFER", Table = "dbo.ST_TransferAccount", TimeColumn = "Transfer_Date", AmountColumn = "Transfer_Fund", BalanceExpr = "T.Card_Balance", Direction = "INTERNAL" },
            new FundSource { Type = "SUBSIDY", Table = "dbo.ST_Subsidy", TimeColumn = "Subsidy_Date", AmountColumn = "Subsidy_Fund", Direction = "IN" },
            new FundSource { Type = "CONSUME", Table = "dbo.XF_Consume", TimeColumn = "Consume_Time", AmountColumn = "Consume_Fund", BalanceExpr = "T.Before_Fund - T.Consume_Fund", OpUserExpr = "T.MOC_No", Direction = "OUT" },
            new FundSource { Type = "REFUND", Table = "dbo.ST_DeleteCard", TimeColumn = "Del_Date", AmountColumn = "Back_Fund", CardNoExpr = "T.Card_No", Direction = "OUT" },
            new FundSource { Type = "ALTER", Table = "dbo.ST_AlterCard", TimeColumn = "Alter_Date", AmountColumn = "Alter_Fee", CardNoExpr = "T.Card_No", Direction = "OUT" },
        };

        private const string RosterSelect = @"SELECT P.Person_No, P.Person_Name, P.Sex, P.Cert_Code, P.Card_No, P.Is_Del,
                       D.Dept_No, D.Dept_Name,
                       ISNULL(C.Card_State, 0) AS Card_State, C.Card_ValidDate,
                       ISNULL(C.Card_Balance, 0) AS Card_Balance,
                       ISNULL(T.Type_Name, '') AS Type_Name, ISNULL(C.Type_No, '') AS Type_No
                  FROM dbo.ST_Person P
                  JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                  LEFT JOIN dbo.ST_Card C ON C.Person_ID = P.Person_ID
                  LEFT JOIN dbo.ST_CardType T ON RTRIM(T.Type_No) = RTRIM(C.Type_No)";

        private static AccountRepRow LoadAccountRep(SqlSession db, string userNo, DateTime start, DateTime end)
        {
            var nameValue = db.Scalar("SELECT TOP 1 User_Name FROM dbo.ST_UserInfo WHERE User_No = @u",
                SqlSession.P("@u", userNo));
            var userName = nameValue == null ? userNo : nameValue.ToString();
            var rows = db.Query<AccountRepRow>(
                "EXEC dbo.st_pd_AccountRep @UserNo, @UserName, @DateBgn, @DateEnd",
                SqlSession.P("@UserNo", userNo), SqlSession.P("@UserName", userName),
                SqlSession.P("@DateBgn", start), SqlSession.P("@DateEnd", end));
            return rows.FirstOrDefault() ?? new AccountRepRow();
        }

        private static Dictionary<string, object> CashierRow(string type, int? count, decimal amount, string direction)
        {
            return new Dictionary<string, object>
            {
                { "opType", type },
                { "count", count ?? 0 },
                { "amount", ReportText.Money(amount) },
                { "direction", direction },
                { "ratio", "0.00%" },
            };
        }

        private static List<ReportColumn> CashierColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("opType", "业务类型", "string", 140),
                ReportColumn.Of("count", "笔数", "int", 90, true),
                ReportColumn.Of("amount", "金额", "money", 140, true),
                ReportColumn.Of("direction", "现金方向", "string", 100),
                ReportColumn.Of("ratio", "占比", "string", 90),
            };
        }

        private static List<ReportColumn> ForegiftColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("typeNo", "帐户类别编号", "string", 110),
                ReportColumn.Of("typeName", "帐户类别名称", "string", 160),
                ReportColumn.Of("foregiftShould", "押金应收", "money", 120, true),
                ReportColumn.Of("foregiftActual", "押金实收", "money", 120, true),
                ReportColumn.Of("chargeShould", "卡费应收", "money", 120, true),
                ReportColumn.Of("chargeActual", "卡费实收", "money", 120, true),
                ReportColumn.Of("alterFee", "换卡工本费", "money", 120, true),
            };
        }

        private static List<ReportColumn> BalanceSummaryColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 120),
                ReportColumn.Of("deptName", "部门名称", "string", 200),
                ReportColumn.Of("personCount", "人数", "int", 90, true),
                ReportColumn.Of("cardBalance", "账户余额", "money", 150, true),
            };
        }

        private static List<ReportColumn> BalanceDetailColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 110),
                ReportColumn.Of("deptName", "部门名称", "string", 170),
                ReportColumn.Of("personNo", "人员编号", "string", 120),
                ReportColumn.Of("personName", "姓名", "string", 100),
                ReportColumn.Of("cardNo", "卡号", "string", 130),
                ReportColumn.Of("cardBalance", "账户余额", "money", 130, true),
            };
        }

        private static List<ReportColumn> CardStateColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 110),
                ReportColumn.Of("deptName", "部门名称", "string", 180),
                ReportColumn.Of("normal", "正常", "int", 90, true),
                ReportColumn.Of("loss", "挂失", "int", 90, true),
                ReportColumn.Of("frozen", "冻结", "int", 90, true),
                ReportColumn.Of("total", "合计", "int", 90, true),
                ReportColumn.Of("lossRate", "挂失率", "string", 90),
                ReportColumn.Of("warn", "预警", "string", 80),
            };
        }

        private static List<ReportColumn> MatrixColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 110),
                ReportColumn.Of("deptName", "部门名称", "string", 160),
                ReportColumn.Of("typeNo", "帐户类别编号", "string", 110),
                ReportColumn.Of("typeName", "帐户类别名称", "string", 140),
                ReportColumn.Of("normal", "正常", "int", 80, true),
                ReportColumn.Of("loss", "挂失", "int", 80, true),
                ReportColumn.Of("frozen", "冻结", "int", 80, true),
            };
        }

        private static List<ReportColumn> FundDetailColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("opTime", "时间", "string", 160),
                ReportColumn.Of("opType", "类型", "string", 110),
                ReportColumn.Of("direction", "方向", "string", 80),
                ReportColumn.Of("personNo", "人员编号", "string", 120),
                ReportColumn.Of("personName", "姓名", "string", 100),
                ReportColumn.Of("cardNo", "卡号", "string", 130),
                ReportColumn.Of("amount", "金额", "money", 120, true),
                ReportColumn.Of("afterBalance", "操作后余额", "money", 130),
                ReportColumn.Of("opUser", "操作员", "string", 110),
                ReportColumn.Of("remark", "备注", "string", 180),
                ReportColumn.Of("sourceTable", "来源表", "string", 180),
            };
        }

        private static List<ReportColumn> RosterColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 110),
                ReportColumn.Of("deptName", "部门名称", "string", 160),
                ReportColumn.Of("personNo", "人员编号", "string", 120),
                ReportColumn.Of("personName", "姓名", "string", 100),
                ReportColumn.Of("sex", "性别", "string", 70),
                ReportColumn.Of("certCode", "证件号码", "string", 180),
                ReportColumn.Of("cardNo", "卡号", "string", 130),
                ReportColumn.Of("typeName", "帐户类别", "string", 120),
                ReportColumn.Of("cardState", "卡状态", "state", 90),
                ReportColumn.Of("validDate", "有效期", "date", 110),
                ReportColumn.Of("cardBalance", "账户余额", "money", 120, true),
                ReportColumn.Of("personState", "人员状态", "state", 90),
            };
        }

        private static List<ReportColumn> RosterExportColumns()
        {
            return new List<ReportColumn>
            {
                ReportColumn.Of("deptNo", "部门编号", "string", 110),
                ReportColumn.Of("deptName", "部门名称", "string", 160),
                ReportColumn.Of("personNo", "人员编号", "string", 120),
                ReportColumn.Of("personName", "姓名", "string", 100),
                ReportColumn.Of("sex", "性别", "string", 70),
                ReportColumn.Of("certCode", "证件号码", "string", 190),
                ReportColumn.Of("cardNo", "卡号", "string", 130),
                ReportColumn.Of("typeName", "帐户类别", "string", 120),
                ReportColumn.Of("cardState", "卡状态", "state", 90),
                ReportColumn.Of("validDate", "有效期", "date", 110),
                ReportColumn.Of("cardBalance", "账户余额", "money", 120, true),
            };
        }

        private static ReportResult EmptyResult(List<ReportColumn> columns)
        {
            return new ReportResult
            {
                columns = columns,
                rows = new List<Dictionary<string, object>>(),
                summary = new Dictionary<string, object>(),
                paging = new ReportPaging { page = 1, pageSize = 0, total = 0 },
            };
        }

        private static object EmptyCashier(DateTime start, DateTime end)
        {
            return new
            {
                from = start.ToString("yyyy-MM-dd"),
                to = end.AddDays(-1).ToString("yyyy-MM-dd"),
                cards = new { opening = "0.00", income = "0.00", expense = "0.00", closing = "0.00", net = "0.00" },
                table = EmptyResult(new List<ReportColumn>
                {
                    ReportColumn.Of("opType", "业务类型"),
                    ReportColumn.Of("amount", "金额", "money"),
                }),
                foregift = EmptyResult(new List<ReportColumn> { ReportColumn.Of("typeNo", "帐户类别编号") }),
            };
        }

        private static HashSet<string> ParseViewColumns(string text)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in (text ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var key = item.Trim();
                if (key == "small" || key == "subsidy" || key == "state" || key == "ending") set.Add(key);
            }
            return set;
        }

        private static HashSet<string> ParseTypes(string text)
        {
            var all = new[] { "RECHARGE", "TAKE", "TRANSFER", "SUBSIDY", "CONSUME", "REFUND", "ALTER" };
            if (string.IsNullOrWhiteSpace(text)) return new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);
            var set = new HashSet<string>(
                text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().ToUpperInvariant()),
                StringComparer.OrdinalIgnoreCase);
            set.IntersectWith(all);
            return set.Count == 0 ? new HashSet<string>(all, StringComparer.OrdinalIgnoreCase) : set;
        }

        /// <summary>人员过滤：数据权限 + 含注销 + 关键字。返回 where 片段（不含 WHERE）。</summary>
        private static string BuildPersonWhere(ReportScope scope, bool includeDeleted, string keyword,
            List<SqlParameter> parameters)
        {
            var where = new StringBuilder("1 = 1");
            if (!includeDeleted) where.Append(" AND ISNULL(P.Is_Del, 0) = 0");
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where.Append(" AND (P.Person_No LIKE @kw OR P.Person_Name LIKE @kw OR P.Card_No LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
            }
            where.Append(scope.Filter("D", parameters));
            return where.ToString();
        }

        private static void BalanceEdge(SqlSession db, ReportScope scope, bool includeDeleted,
            out decimal opening, out decimal closing)
        {
            var parameters = new List<SqlParameter>();
            var where = BuildPersonWhere(scope, includeDeleted, null, parameters);
            closing = ToDecimal(db.Scalar(
                @"SELECT ISNULL(SUM(ISNULL(C.Card_Balance, 0)), 0)
                    FROM dbo.ST_Person P
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                    LEFT JOIN dbo.ST_Card C ON C.Person_ID = P.Person_ID
                   WHERE " + where, parameters.ToArray()));
            opening = 0m;
        }

        private static decimal ActualForegift(SqlSession db, string typeNo, string kind)
        {
            var column = kind == "charge" ? "Card_Charge" : "Card_Foregift";
            var value = db.Scalar(
                "SELECT ISNULL(SUM(ISNULL(C." + column + ", 0)), 0) " +
                "FROM dbo.ST_Card C JOIN dbo.ST_Person P ON P.Person_ID = C.Person_ID " +
                "WHERE ISNULL(P.Is_Del, 0) = 0 AND RTRIM(C.Type_No) = @t",
                SqlSession.P("@t", (typeNo ?? string.Empty).Trim()));
            return ToDecimal(value);
        }

        private static List<Dictionary<string, object>> BalanceSummaryRows(SqlSession db, ReportScope scope,
            DateTime asOf, bool includeDeleted)
        {
            var parameters = new List<SqlParameter>();
            var where = BuildPersonWhere(scope, includeDeleted, null, parameters);
            var rows = db.Query<BalanceSummaryRow>(
                @"SELECT D.Dept_No, D.Dept_Name, COUNT(1) AS Person_Count,
                         ISNULL(SUM(ISNULL(C.Card_Balance, 0)), 0) AS Card_Balance,
                         ISNULL(SUM(ISNULL(C.Card_SmallBalance, 0)), 0) AS Small_Balance,
                         ISNULL(SUM(ISNULL(C.Subsidy_Fund, 0)), 0) AS Subsidy_Fund
                    FROM dbo.ST_Person P
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                    LEFT JOIN dbo.ST_Card C ON C.Person_ID = P.Person_ID
                   WHERE " + where + @"
                   GROUP BY D.Dept_No, D.Dept_Name
                   ORDER BY D.Dept_No", parameters.ToArray());

            return rows.Select(r => new Dictionary<string, object>
            {
                { "deptNo", r.Dept_No },
                { "deptName", r.Dept_Name },
                { "personCount", r.Person_Count },
                { "cardBalance", ReportText.Money(r.Card_Balance) },
                { "smallBalance", ReportText.Money(r.Small_Balance) },
                { "subsidyBalance", ReportText.Money(r.Subsidy_Fund) },
            }).ToList();
        }

        private static List<Dictionary<string, object>> SnapshotRows(SqlSession db, string period, ReportScope scope)
        {
            var exists = db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_ReportSnapshot', 'U') IS NULL THEN 0 ELSE 1 END");
            if (exists == 0) return null;
            var rows = db.Query<SnapshotRow>(
                @"SELECT S.Dept_No, ISNULL(D.Dept_Name, '') AS Dept_Name, S.Person_Count,
                         S.Card_Balance, S.Small_Balance, S.Subsidy_Balance
                    FROM dbo.BS_ReportSnapshot S
                    LEFT JOIN dbo.ST_Department D ON D.Dept_No = S.Dept_No
                   WHERE S.Period = @p ORDER BY S.Dept_No", SqlSession.P("@p", period));
            if (!scope.All)
                rows = rows.Where(r => scope.DeptNos.Contains((r.Dept_No ?? string.Empty).Trim(),
                    StringComparer.OrdinalIgnoreCase)).ToList();
            return rows.Select(r => new Dictionary<string, object>
            {
                { "deptNo", r.Dept_No },
                { "deptName", r.Dept_Name },
                { "personCount", r.Person_Count },
                { "cardBalance", ReportText.Money(r.Card_Balance) },
                { "smallBalance", ReportText.Money(r.Small_Balance) },
                { "subsidyBalance", ReportText.Money(r.Subsidy_Balance) },
            }).ToList();
        }

        private static decimal EndingBalance(SqlSession db, BalanceDetailRow row)
        {
            var value = db.Scalar(
                "SELECT TOP 1 Mny_Sum FROM dbo.st_fn_PersonTransStat(@PersonID, @b, @e, @deptNo)",
                SqlSession.P("@PersonID", row.Person_ID),
                SqlSession.P("@b", new DateTime(1900, 1, 1)),
                SqlSession.P("@e", DateTime.Today.AddDays(1)),
                SqlSession.P("@deptNo", row.Dept_No ?? string.Empty));
            return ToDecimal(value);
        }

        private static List<StateRow> StateRows(SqlSession db, ReportScope scope, string typeNos)
        {
            var parameters = new List<SqlParameter>();
            var where = new StringBuilder("ISNULL(P.Is_Del, 0) = 0");
            AppendTypeFilter(where, typeNos, parameters);
            where.Append(scope.Filter("D", parameters));
            return db.Query<StateRow>(
                @"SELECT D.Dept_No, D.Dept_Name,
                         SUM(CASE WHEN ISNULL(C.Card_State, 0) = 0 THEN 1 ELSE 0 END) AS normal,
                         SUM(CASE WHEN C.Card_State = 1 THEN 1 ELSE 0 END) AS loss,
                         SUM(CASE WHEN C.Card_State = 2 THEN 1 ELSE 0 END) AS frozen
                    FROM dbo.ST_Card C
                    JOIN dbo.ST_Person P ON P.Person_ID = C.Person_ID
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                   WHERE " + where + @"
                   GROUP BY D.Dept_No, D.Dept_Name ORDER BY D.Dept_No", parameters.ToArray());
        }

        private static List<MatrixRow> MatrixRows(SqlSession db, ReportScope scope, string typeNos)
        {
            var parameters = new List<SqlParameter>();
            var where = new StringBuilder("ISNULL(P.Is_Del, 0) = 0");
            AppendTypeFilter(where, typeNos, parameters);
            where.Append(scope.Filter("D", parameters));
            return db.Query<MatrixRow>(
                @"SELECT D.Dept_No, D.Dept_Name, RTRIM(C.Type_No) AS Type_No, T.Type_Name,
                         SUM(CASE WHEN ISNULL(C.Card_State, 0) = 0 THEN 1 ELSE 0 END) AS normal,
                         SUM(CASE WHEN C.Card_State = 1 THEN 1 ELSE 0 END) AS loss,
                         SUM(CASE WHEN C.Card_State = 2 THEN 1 ELSE 0 END) AS frozen
                    FROM dbo.ST_Card C
                    JOIN dbo.ST_Person P ON P.Person_ID = C.Person_ID
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                    LEFT JOIN dbo.ST_CardType T ON RTRIM(T.Type_No) = RTRIM(C.Type_No)
                   WHERE " + where + @"
                   GROUP BY D.Dept_No, D.Dept_Name, RTRIM(C.Type_No), T.Type_Name
                   ORDER BY D.Dept_No, Type_No", parameters.ToArray());
        }

        private static void AppendTypeFilter(StringBuilder where, string typeNos, List<SqlParameter> parameters)
        {
            var types = (typeNos ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            if (types.Count == 0) return;
            var names = new List<string>();
            for (var i = 0; i < types.Count; i++)
            {
                names.Add("@tp" + i);
                parameters.Add(SqlSession.P("@tp" + i, types[i]));
            }
            where.Append(" AND RTRIM(C.Type_No) IN (" + string.Join(",", names) + ")");
        }

        private static List<StateRow> DailyStateRows(SqlSession db, ReportScope scope, DateTime date, string typeNos)
        {
            var parameters = new List<SqlParameter> { SqlSession.P("@d", date) };
            var scopeSql = scope.Filter("D", parameters);
            return db.Query<StateRow>(
                @"SELECT D.Dept_No, D.Dept_Name,
                         SUM(ISNULL(E.Using_Count, 0)) AS normal,
                         SUM(ISNULL(E.Loss_Count, 0)) AS loss,
                         SUM(ISNULL(E.Logout_Count, 0)) AS frozen
                    FROM dbo.ST_EveryDayCard E
                    JOIN dbo.ST_Department D ON D.Dept_No = E.Dept_No
                   WHERE CAST(E.Card_Date AS DATE) = @d" + scopeSql + @"
                   GROUP BY D.Dept_No, D.Dept_Name ORDER BY D.Dept_No", parameters.ToArray());
        }

        private static ReportResult BuildStateTable(List<StateRow> rows, decimal warn)
        {
            var items = rows.Select(r =>
            {
                var total = r.normal + r.loss + r.frozen;
                var rate = total == 0 ? 0m : (decimal)r.loss / total;
                return new Dictionary<string, object>
                {
                    { "deptNo", r.Dept_No },
                    { "deptName", r.Dept_Name },
                    { "normal", r.normal },
                    { "loss", r.loss },
                    { "frozen", r.frozen },
                    { "total", total },
                    { "lossRate", (rate * 100m).ToString("0.00", CultureInfo.InvariantCulture) + "%" },
                    { "warn", rate > warn ? "超阈值" : string.Empty },
                };
            }).ToList();

            return new ReportResult
            {
                columns = CardStateColumns(),
                rows = items,
                summary = new Dictionary<string, object>
                {
                    { "normal", items.Sum(r => Convert.ToInt32(r["normal"])) },
                    { "loss", items.Sum(r => Convert.ToInt32(r["loss"])) },
                    { "frozen", items.Sum(r => Convert.ToInt32(r["frozen"])) },
                    { "total", items.Sum(r => Convert.ToInt32(r["total"])) },
                },
                paging = new ReportPaging { page = 1, pageSize = items.Count, total = items.Count },
            };
        }

        private static ReportResult BuildMatrixTable(List<MatrixRow> rows)
        {
            return new ReportResult
            {
                columns = MatrixColumns(),
                rows = rows.Select(r => new Dictionary<string, object>
                {
                    { "deptNo", r.Dept_No },
                    { "deptName", r.Dept_Name },
                    { "typeNo", r.Type_No },
                    { "typeName", r.Type_Name },
                    { "normal", r.normal },
                    { "loss", r.loss },
                    { "frozen", r.frozen },
                }).ToList(),
                summary = new Dictionary<string, object>(),
                paging = new ReportPaging { page = 1, pageSize = rows.Count, total = rows.Count },
            };
        }

        private static decimal CompareLastMonth(SqlSession db, ReportScope scope, string typeNos)
        {
            var parameters = new List<SqlParameter>();
            var where = new StringBuilder("ISNULL(P.Is_Del, 0) = 0");
            where.Append(scope.Filter("D", parameters));
            parameters.Add(SqlSession.P("@cut", new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)));
            var last = db.Scalar(
                @"SELECT COUNT(1) FROM dbo.ST_Card C
                    JOIN dbo.ST_Person P ON P.Person_ID = C.Person_ID
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                   WHERE " + where + @" AND ISNULL(C.Card_NewDate, C.Update_Time) < @cut",
                parameters.ToArray());
            return ToDecimal(last);
        }

        /// <summary>按类型与方向汇总七张流水表，返回按时间倒序的全量行。</summary>
        private static List<FundRow> QueryFundDetail(SqlSession db, ReportScope scope, DateTime start, DateTime end,
            HashSet<string> types, string keyword, string direction, int perSourceTake)
        {
            var rows = new List<FundRow>();
            foreach (var source in FundSources)
            {
                if (types.Count > 0 && !types.Contains(source.Type)) continue;
                if (!string.IsNullOrWhiteSpace(direction)
                    && !string.Equals(direction.Trim(), source.Direction, StringComparison.OrdinalIgnoreCase)) continue;
                rows.AddRange(ProjectFund(db, scope, source, keyword, start, end, Math.Max(1, perSourceTake)));
            }

            return rows.OrderByDescending(r => r.Op_Time).ThenByDescending(r => r.IdKey).ToList();
        }

        private static Dictionary<string, object> FundRowView(FundRow r)
        {
            return new Dictionary<string, object>
            {
                { "opTime", ReportText.Time(r.Op_Time) },
                { "opType", r.Op_Type },
                { "opTypeText", TypeText(r.Op_Type) },
                { "direction", r.Direction },
                { "personNo", r.Person_No },
                { "personName", r.Person_Name },
                { "cardNo", r.Card_No },
                { "amount", ReportText.Money(r.Amount) },
                { "afterBalance", r.After_Balance.HasValue ? ReportText.Money(r.After_Balance) : string.Empty },
                { "opUser", r.Op_User },
                { "remark", r.Remark },
                { "sourceTable", r.Source_Table },
                { "sourceKey", r.IdKey },
            };
        }

        /// <summary>
        /// 把单张流水表投影成统一形态。流水表普遍没有 Card_No 列，卡号统一从 ST_Person 取；
        /// 销户/换卡流水自身带 Card_No，则优先用流水上的原卡号。
        /// </summary>
        private static List<FundRow> ProjectFund(SqlSession db, ReportScope scope, FundSource source,
            string keyword, DateTime start, DateTime end, int take)
        {
            var parameters = new List<SqlParameter> { SqlSession.P("@b", start), SqlSession.P("@e", end) };
            var where = new StringBuilder("T." + source.TimeColumn + " >= @b AND T." + source.TimeColumn + " < @e");
            where.Append(scope.Filter("D", parameters));
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                where.Append(" AND (P.Person_No LIKE @kw OR P.Person_Name LIKE @kw OR ISNULL(")
                     .Append(source.CardNoExpr).Append(", '') LIKE @kw)");
                parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
            }

            var balanceExpr = string.IsNullOrWhiteSpace(source.BalanceExpr) ? "NULL" : source.BalanceExpr;
            var sql = string.Format(CultureInfo.InvariantCulture,
                @"SELECT TOP (@take) T.ID_KEY AS IdKey, '{0}' AS Op_Type,
                         T.{1} AS Op_Time,
                         ISNULL(T.{2}, 0) AS Amount,
                         {3} AS After_Balance,
                         P.Person_No, P.Person_Name,
                         {4} AS Card_No,
                         {5} AS Op_User,
                         T.Remark,
                         '{6}' AS Source_Table
                    FROM {6} T
                    JOIN dbo.ST_Person P ON P.Person_ID = T.Person_ID
                    JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID
                   WHERE {7}
                   ORDER BY T.{1} DESC",
                source.Type, source.TimeColumn, source.AmountColumn, balanceExpr,
                source.CardNoExpr, source.OpUserExpr, source.Table, where);

            parameters.Add(SqlSession.P("@take", take));
            var rows = db.Query<FundRow>(sql, parameters.ToArray());
            foreach (var row in rows) row.Direction = source.Direction;
            return rows;
        }

        private static string TypeText(string type)
        {
            switch (type)
            {
                case "RECHARGE": return "充值";
                case "TAKE": return "取款";
                case "TRANSFER": return "转账";
                case "SUBSIDY": return "补贴";
                case "CONSUME": return "消费";
                case "REFUND": return "退款";
                case "ALTER": return "换卡";
                default: return type;
            }
        }

        private static FundSummaryResult FundSummary(IList<FundRow> rows)
        {
            decimal income = 0, expense = 0;
            foreach (var row in rows)
            {
                if (string.Equals(row.Direction, "IN", StringComparison.OrdinalIgnoreCase)) income += row.Amount;
                else if (string.Equals(row.Direction, "OUT", StringComparison.OrdinalIgnoreCase)) expense += row.Amount;
            }
            return new FundSummaryResult
            {
                In = ReportText.Money(income),
                Out = ReportText.Money(expense),
                Net = ReportText.Money(income - expense),
                Count = rows.Count,
            };
        }

        /// <summary>花名册数据；无数据权限时返回 null，由调用方给空结果。</summary>
        private object RosterData(SqlSession db, string deptNos, bool includeDeleted, string keyword,
            string scopeMode, int page, int pageSize, bool fullCert)
        {
            page = Math.Max(1, page);
            pageSize = Clamp(pageSize <= 0 ? 200 : pageSize, 1, 2000);

            var scope = ReportScope.Load(db, BsIdentity.UserNo(User), scopeMode == "all" ? null : deptNos);
            if (scope.Empty) return null;

            var parameters = new List<SqlParameter>();
            var where = BuildPersonWhere(scope, includeDeleted, keyword, parameters);
            var total = db.ScalarInt(
                "SELECT COUNT(1) FROM dbo.ST_Person P JOIN dbo.ST_Department D ON D.Dept_ID = P.Dept_ID WHERE " + where,
                parameters.ToArray());

            var paged = new List<SqlParameter>(parameters)
            {
                SqlSession.P("@skip", (page - 1) * pageSize),
                SqlSession.P("@take", pageSize),
            };
            var rows = db.Query<RosterRow>(RosterSelect + " WHERE " + where +
                " ORDER BY D.Dept_No, P.Person_No OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", paged.ToArray());

            var canPrivacy = Can("card:report:roster:privacy");
            var withFull = fullCert && canPrivacy;
            var items = rows.Select(r => new Dictionary<string, object>
            {
                { "deptNo", r.Dept_No },
                { "deptName", r.Dept_Name },
                { "personNo", r.Person_No },
                { "personName", r.Person_Name },
                { "sex", r.Sex },
                { "certCode", withFull ? (r.Cert_Code ?? string.Empty) : ReportText.MaskCert(r.Cert_Code) },
                { "cardNo", r.Card_No },
                { "typeNo", r.Type_No },
                { "typeName", r.Type_Name },
                { "cardState", string.IsNullOrEmpty(r.Card_No) ? -1 : r.Card_State },
                { "validDate", ReportText.Date(r.Card_ValidDate) },
                { "cardBalance", ReportText.Money(r.Card_Balance) },
                { "personState", r.Is_Del == true ? 1 : 0 },
            }).ToList();

            var groups = items
                .GroupBy(x => new { deptNo = Convert.ToString(x["deptNo"]), deptName = Convert.ToString(x["deptName"]) })
                .Select(g => new
                {
                    deptNo = g.Key.deptNo,
                    deptName = g.Key.deptName,
                    personCount = g.Count(),
                    openCount = g.Count(x => !string.IsNullOrEmpty(Convert.ToString(x["cardNo"]))),
                }).ToList();

            return new
            {
                table = new ReportResult
                {
                    columns = RosterColumns(),
                    rows = items,
                    summary = new Dictionary<string, object>
                    {
                        { "personName", "合计" },
                        { "personNo", total },
                        { "cardBalance", ReportText.Money(items.Sum(x => ToDecimal(x["cardBalance"]))) },
                    },
                    paging = new ReportPaging { page = page, pageSize = pageSize, total = total },
                },
                groups = groups,
                canPrivacy = canPrivacy,
            };
        }

        private static string ExportName(string title, DateTime start, DateTime end)
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            return string.Format(CultureInfo.InvariantCulture, "{0}_{1:yyyyMMdd}_{2:yyyyMMdd}_{3}.xlsx",
                title, start, end, stamp);
        }

        private static decimal ToDecimal(object value)
        {
            if (value == null) return 0m;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            decimal result;
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out result) ? result : 0m;
        }
    }
}

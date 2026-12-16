using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Consume
{

/// <summary>
/// 消费管理 - 汇总报表（菜单 900241–900246，文档《消费管理-汇总报表》22 个接口）。
/// 口径：数据源 = XF_Consume UNION ALL XF_ConsumeHistory（历史表缺失自动退化）；
/// 人员须存在于 ST_Person(未删除)、ST_Card 且有 ST_SubSysRight('SF') 授权；
/// 后端返回"维度 × 餐别"长表，前端透视成动态列（餐别增删无需改代码）。
/// </summary>
[RoutePrefix("api/consume/summary")]
    public class BsConsumeSummaryController : BsConsumeControllerBase
{
    private const int MaxSpanDays = 366;
    private const int MaxPersonRows = 5000;
    private const int SyncLimit = 5000;

    private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

    /* ==================== 1. 部门餐别汇总 ==================== */

    [HttpGet]
        [Route("dept")]
        [BsRequire("consume:summary:dept")]
    public IHttpActionResult Dept([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadDept(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("dept/repasts")]
        [BsRequire("consume:summary:dept")]
    public IHttpActionResult DeptRepasts([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = CheckRange(query, out var bgn, out var end);
            if (error != null) return BsApi.BadRequest(error);
            var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
            var src = SourceSql(db, query.includeHistory ?? true);
            var rows = db.QueryRows(@"
SELECT DISTINCT ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo,
       ISNULL(r.Repast_Name, N'未分类') AS repastName
  FROM " + src + @"
  LEFT JOIN dbo.SF_Repast r ON r.Repast_No = src.Repast_No
 WHERE src.Consume_Time >= @bgn AND src.Consume_Time <= @end", ps.ToArray());
            return BsApi.Ok(new { columns = OrderColumns(rows) });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("dept/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult DeptExport(ConsumeSummaryQuery query)
    {
        return SummaryExport("dept", query, "部门餐别汇总表", "consume.summary.dept");
    }

    /* ==================== 2. 人员餐别汇总 ==================== */

    [HttpGet]
        [Route("person")]
        [BsRequire("consume:summary:person")]
    public IHttpActionResult Person([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadPerson(db, query, out var data, out var failCode);
            if (error != null) return failCode != null ? BsApi.Fail(HttpStatusCode.Conflict, failCode, error) : BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("person/{personId:int}")]
        [BsRequire("consume:summary:person")]
    public IHttpActionResult PersonTrend(int personId, [FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = CheckRange(query, out var bgn, out var end);
            if (error != null) return BsApi.BadRequest(error);
            var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end), SqlSession.P("@pid", personId) };
            var src = SourceSql(db, query.includeHistory ?? true);
            var rows = db.QueryRows(@"
SELECT CONVERT(varchar(10), src.Consume_Time, 23) AS day,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund
  FROM " + src + @"
  JOIN dbo.ST_Person p ON p.Person_ID = src.Person_ID AND ISNULL(p.Is_Del, 0) = 0
  JOIN dbo.ST_Card cd ON cd.Person_ID = p.Person_ID
 WHERE src.Consume_Time >= @bgn AND src.Consume_Time <= @end
   AND ISNULL(src.System_No, 'SF') = 'SF'
   AND src.Person_ID = @pid
 GROUP BY CONVERT(varchar(10), src.Consume_Time, 23)
 ORDER BY day", ps.ToArray());
            var totalFund = rows.Sum(r => ToDecimal(r["fund"]));
            return BsApi.Ok(new { personId, items = rows, dayCount = rows.Count, totalFund });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("person/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult PersonExport(ConsumeSummaryQuery query)
    {
        return SummaryExport("person", query, "人员餐别汇总表", "consume.summary.person");
    }

    /* ==================== 3. 餐别日报表 ==================== */

    [HttpGet]
        [Route("repast")]
        [BsRequire("consume:summary:repast")]
    public IHttpActionResult RepastDay([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadRepastDay(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("repast/person")]
        [BsRequire("consume:summary:repast")]
    public IHttpActionResult RepastPerson([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadRepastPerson(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("repast/sections")]
        [BsRequire("consume:summary:repast")]
    public IHttpActionResult RepastSections()
    {
        var db = SqlAccess.Open();
        try
        {
            var sections = db.QueryRows("SELECT Sect_No AS sectionNo, Sect_Name AS sectionName FROM dbo.XF_Section ORDER BY Sect_No");
            var areas = db.QueryRows(@"SELECT a.Area_No AS areaNo, a.Area_Name AS areaName, a.Sect_No AS sectionNo, s.Sect_Name AS sectionName
  FROM dbo.XF_Area a LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No ORDER BY a.Area_No");
            var mocs = db.QueryRows(@"SELECT MOC_No AS mocNo, MOC_Name AS mocName, Area_No AS areaNo
  FROM dbo.ST_Moc WHERE ISNULL(MOC_Type, 'MOC') = 'MOC' ORDER BY MOC_No");
            return BsApi.Ok(new { sections, areas, mocs, repasts = LoadRepastColumns(db) });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("repast/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult RepastExport(ConsumeSummaryQuery query)
    {
        var kind = string.Equals(query.grain, "person", StringComparison.OrdinalIgnoreCase) ? "repastPerson" : "repastDay";
        return SummaryExport(kind, query, kind == "repastPerson" ? "人员餐别日报表" : "餐别日报表", "consume.summary.repast");
    }

    /* ==================== 4. 机台 / 食堂餐别汇总 ==================== */

    [HttpGet]
        [Route("moc")]
        [BsRequire("consume:summary:moc")]
    public IHttpActionResult Moc([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = string.Equals(query.dimension, "section", StringComparison.OrdinalIgnoreCase)
                ? LoadSection(db, query, out var data)
                : LoadMoc(db, query, out data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("moc/section")]
        [BsRequire("consume:summary:moc")]
    public IHttpActionResult MocSection([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadSection(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("moc/options")]
        [BsRequire("consume:summary:moc")]
    public IHttpActionResult MocOptions()
    {
        var db = SqlAccess.Open();
        try
        {
            var sections = db.QueryRows("SELECT Sect_No AS sectionNo, Sect_Name AS sectionName FROM dbo.XF_Section ORDER BY Sect_No");
            var areas = db.QueryRows(@"SELECT a.Area_No AS areaNo, a.Area_Name AS areaName, a.Sect_No AS sectionNo
  FROM dbo.XF_Area a ORDER BY a.Area_No");
            var mocs = db.QueryRows(@"SELECT MOC_No AS mocNo, MOC_Name AS mocName, Area_No AS areaNo
  FROM dbo.ST_Moc WHERE ISNULL(MOC_Type, 'MOC') = 'MOC' ORDER BY MOC_No");
            var repasts = LoadRepastColumns(db);
            return BsApi.Ok(new { sections, areas, mocs, repasts });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("moc/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult MocExport(ConsumeSummaryQuery query)
    {
        var kind = string.Equals(query.dimension, "section", StringComparison.OrdinalIgnoreCase) ? "section" : "moc";
        return SummaryExport(kind, query, kind == "section" ? "食堂餐别汇总表" : "机台餐别汇总表", "consume.summary.moc");
    }

    /* ==================== 5. 品种消费汇总 ==================== */

    [HttpGet]
        [Route("ware")]
        [BsRequire("consume:summary:ware")]
    public IHttpActionResult Ware([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadWare(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("ware/top")]
        [BsRequire("consume:summary:ware")]
    public IHttpActionResult WareTop([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var limit = query.limit <= 0 ? 10 : Math.Min(query.limit, 50);
            query.sort = "fund_desc";
            var error = LoadWare(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            var items = ((List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data))
                .Take(limit).ToList();
            var totalFund = ToDecimal(data.GetType().GetProperty("summary").GetValue(data) is Dictionary<string, object> s ? s["fund"] : 0m);
            return BsApi.Ok(new { items, totalFund, limit });
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("ware/{wareId:int}/detail")]
        [BsRequire("consume:summary:drill")]
    public IHttpActionResult WareDetail(int wareId, [FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = CheckRange(query, out var bgn, out var end);
            if (error != null) return BsApi.BadRequest(error);
            var ps = new List<SqlParameter>
            {
                SqlSession.P("@bgn", bgn), SqlSession.P("@end", end), SqlSession.P("@wid", wareId),
            };
            var rows = db.QueryRows(@"
SELECT TOP 500 x.detailId, x.idKey, x.consumeTime,
       p.Person_No AS personNo, p.Person_Name AS personName, dp.Dept_Name AS deptName,
       x.mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(x.mocNo, '')) AS mocName,
       x.copy, x.price, x.fund
  FROM (
    SELECT xd.id_key AS detailId, c.ID_KEY AS idKey, c.Consume_Time AS consumeTime, c.Person_ID AS personId,
           c.MOC_No AS mocNo, xd.ware_copies AS copy, xd.ware_price AS price, xd.ware_funds AS fund
      FROM dbo.XF_ConsumeDetail xd
      JOIN dbo.XF_Consume c ON xd.person_id = c.Person_ID
       AND ((ISNULL(c.COM_No, '') <> '' AND xd.order_no = c.COM_No) OR xd.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20)))
     WHERE xd.ware_id = @wid AND c.Consume_Time >= @bgn AND c.Consume_Time <= @end
    UNION ALL
    -- 主表有菜品但无子表明细：按只有一个菜品补一条钻取明细
    SELECT 0 AS detailId, c.ID_KEY AS idKey, c.Consume_Time AS consumeTime, c.Person_ID AS personId,
           c.MOC_No AS mocNo,
           CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0 THEN c.Consume_Copy
                WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -1 ELSE 1 END AS copy,
           CAST(CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0
                     THEN c.Consume_Fund / CAST(c.Consume_Copy AS decimal(18, 4))
                     WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -c.Consume_Fund
                     ELSE c.Consume_Fund END AS decimal(18, 2)) AS price,
           c.Consume_Fund AS fund
      FROM dbo.XF_Consume c
     WHERE c.Ware_ID = @wid AND c.Consume_Time >= @bgn AND c.Consume_Time <= @end
       AND NOT EXISTS (SELECT 1 FROM dbo.XF_ConsumeDetail d WHERE d.person_id = c.Person_ID
           AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20))))
  ) x
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = x.personId
  LEFT JOIN dbo.ST_Department dp ON dp.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = x.mocNo
 ORDER BY x.consumeTime DESC", ps.ToArray());
            return BsApi.Ok(new { wareId, items = rows, total = rows.Count });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("ware/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult WareExport(ConsumeSummaryQuery query)
    {
        return SummaryExport("ware", query, "品种消费汇总表", "consume.summary.ware");
    }

    /* ==================== 6. 二维码消费汇总 ==================== */

    [HttpGet]
        [Route("qrcode")]
        [BsRequire("consume:summary:qrcode")]
    public IHttpActionResult Qrcode([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = LoadQrcode(db, query, out var data);
            if (error != null) return BsApi.BadRequest(error);
            return BsApi.Ok(data);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("qrcode/reasons")]
        [BsRequire("consume:summary:qrcode")]
    public IHttpActionResult QrcodeReasons([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = CheckRange(query, out var bgn, out var end);
            if (error != null) return BsApi.BadRequest(error);
            var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
            var rows = db.QueryRows(@"
SELECT CASE WHEN ISNULL(q.recv_info, '') = '' THEN N'未知' ELSE LEFT(q.recv_info, 50) END AS reason,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(q.Consume_Fund, 0)), 0) AS fund
  FROM dbo.XF_PayRecord q
 WHERE q.Pay_state = 2 AND q.Consume_Time >= @bgn AND q.Consume_Time <= @end
 GROUP BY CASE WHEN ISNULL(q.recv_info, '') = '' THEN N'未知' ELSE LEFT(q.recv_info, 50) END
 ORDER BY COUNT(1) DESC", ps.ToArray());
            return BsApi.Ok(new { items = rows, total = rows.Sum(r => ToInt(r["cnt"])) });
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("qrcode/reconcile")]
        [BsRequire("consume:summary:qrcode")]
    public IHttpActionResult QrcodeReconcile([FromUri] ConsumeSummaryQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var error = CheckRange(query, out var bgn, out var end);
            if (error != null) return BsApi.BadRequest(error);
            var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
            var rows = db.QueryRows(@"
SELECT q.ID_Key AS idKey, q.OrderID AS orderId, q.Consume_Time AS consumeTime, q.Moc_No AS mocNo,
       ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(q.Moc_No, '')) AS mocName,
       p.Person_No AS personNo, p.Person_Name AS personName, q.Consume_Fund AS fund,
       LEFT(ISNULL(q.recv_info, ''), 200) AS recvInfo
  FROM dbo.XF_PayRecord q
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = q.Person_id
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = q.Moc_No
 WHERE q.Pay_state = 1 AND q.Consume_Time >= @bgn AND q.Consume_Time <= @end
   AND NOT EXISTS (SELECT 1 FROM dbo.XF_Consume c
                    WHERE (q.OrderID IS NOT NULL AND q.OrderID <> '' AND c.OrderID = q.OrderID)
                       OR (q.OrderID IS NOT NULL AND q.OrderID <> '' AND c.COM_No = q.OrderID))
 ORDER BY q.Consume_Time DESC", ps.ToArray());
            return BsApi.Ok(new { items = rows, total = rows.Count, fund = rows.Sum(r => ToDecimal(r["fund"])) });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("qrcode/export")]
        [BsRequire("consume:summary:export")]
    public IHttpActionResult QrcodeExport(ConsumeSummaryQuery query)
    {
        return SummaryExport("qrcode", query, "二维码消费汇总", "consume.summary.qrcode");
    }

    /* ==================== 公共：基础过滤 ==================== */

    private static string CheckRange(ConsumeSummaryQuery query, out DateTime bgn, out DateTime end)
    {
        var defaultEnd = query.endTime ?? (query.beginTime.HasValue ? query.beginTime.Value.Date : DateTime.Now);
        var defaultBgn = query.beginTime ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        var error = ConsumeReportUtil.CheckRange(defaultBgn, defaultEnd, MaxSpanDays, out bgn, out end);
        return error;
    }

    /// <summary>数据源：当期 ∪ 历史（历史表缺失时自动退化为当期）。</summary>
    private static string SourceSql(SqlSession db, bool includeHistory)
    {
        const string cols = "ID_KEY, Person_ID, System_No, Consume_Time, Consume_Fund, Consume_Copy, Consume_TimeLen, Repast_No, MOC_No, Ware_ID, Data_Type";
        var hasHistory = includeHistory &&
            db.ScalarInt("SELECT CASE WHEN OBJECT_ID(N'dbo.XF_ConsumeHistory', N'U') IS NULL THEN 0 ELSE 1 END") > 0;
        var sql = "(SELECT " + cols + " FROM dbo.XF_Consume WHERE Consume_Time >= @bgn AND Consume_Time <= @end";
        if (hasHistory)
            sql += " UNION ALL SELECT " + cols + " FROM dbo.XF_ConsumeHistory WHERE Consume_Time >= @bgn AND Consume_Time <= @end";
        return sql + ") src";
    }

    /// <param name="extraJoins">需要在 WHERE 之前追加的 JOIN 片段（调用方切勿再把 JOIN 拼到返回值末尾，否则会形成 WHERE ... JOIN 语法错误）。</param>
    private static string BaseFrom(SqlSession db, ConsumeSummaryQuery query, List<SqlParameter> ps, string extraJoins = "")
    {
        var src = SourceSql(db, query.includeHistory ?? true);
        var sql = @"
  FROM " + src + @"
  JOIN dbo.ST_Person p ON p.Person_ID = src.Person_ID AND ISNULL(p.Is_Del, 0) = 0
  JOIN dbo.ST_Card cd ON cd.Person_ID = p.Person_ID
  LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
  LEFT JOIN dbo.SF_Repast r ON r.Repast_No = src.Repast_No
  LEFT JOIN dbo.ST_Moc bm ON bm.MOC_No = src.MOC_No AND ISNULL(bm.MOC_Type, 'MOC') = 'MOC'
  LEFT JOIN dbo.XF_Area ba ON ba.Area_No = bm.Area_No
  LEFT JOIN dbo.XF_Section bs ON bs.Sect_No = ba.Sect_No" + extraJoins + @"
 WHERE src.Consume_Time >= @bgn AND src.Consume_Time <= @end
   AND ISNULL(src.System_No, 'SF') = 'SF'
   AND EXISTS (SELECT 1 FROM dbo.ST_SubSysRight s WHERE s.Person_ID = p.Person_ID AND s.System_No = 'SF')";

        if (!string.IsNullOrWhiteSpace(query.deptNo))
        {
            sql += " AND d.Dept_No LIKE @deptLike";
            ps.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
        }
        var deptIds = ConsumeReportUtil.ParseInts(query.deptIds);
        if (deptIds.Count > 0) sql += " AND p.Dept_ID IN (" + ConsumeReportUtil.SqlInInts(deptIds) + ")";
        var repastNos = ConsumeReportUtil.ParseList(query.repastNos);
        if (repastNos.Count > 0)
            sql += " AND ISNULL(NULLIF(src.Repast_No, ''), '0') IN (" + ConsumeReportUtil.SqlInStrings(repastNos) + ")";
        var mocNos = ConsumeReportUtil.ParseList(query.mocNos);
        if (!string.IsNullOrWhiteSpace(query.mocNo)) mocNos.Add(ConsumeBiz.Trim(query.mocNo));
        if (mocNos.Count > 0)
            sql += " AND src.MOC_No IN (" + ConsumeReportUtil.SqlInStrings(mocNos.Distinct()) + ")";
        return sql;
    }

    private static List<Dictionary<string, object>> OrderColumns(IEnumerable<Dictionary<string, object>> rows)
    {
        return rows
            .GroupBy(r => (Text(r["repastNo"]), Text(r["repastName"])))
            .Select(g => g.First())
            .OrderBy(r => Text(r["repastNo"]) == "0" ? 1 : 0)
            .ThenBy(r => Text(r["repastNo"]), StringComparer.Ordinal)
            .ToList();
    }

    private static List<Dictionary<string, object>> LoadRepastColumns(SqlSession db)
    {
        return db.QueryRows(@"SELECT Repast_No AS repastNo, ISNULL(Repast_Name, N'未分类') AS repastName
  FROM dbo.SF_Repast ORDER BY Repast_No");
    }

    private static object SumDict(SqlSession db, string fromWhere, List<SqlParameter> ps)
    {
        var row = db.QuerySingleRow(@"
SELECT COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Copy, 0)), 0) AS copy,
       ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund,
       ISNULL(SUM(CASE WHEN src.Consume_Fund > 0 THEN src.Consume_Fund ELSE 0 END), 0) AS posFund,
       ISNULL(SUM(CASE WHEN src.Consume_Fund < 0 THEN src.Consume_Fund ELSE 0 END), 0) AS negFund,
       COUNT(DISTINCT src.Person_ID) AS personCount" + fromWhere, ps.ToArray());
        return row ?? new Dictionary<string, object>();
    }

    /* ==================== 各维度加载 ==================== */

    private static string LoadDept(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var fromWhere = BaseFrom(db, query, ps);
        var rows = db.QueryRows(@"
SELECT ISNULL(d.Dept_No, '') AS deptNo, ISNULL(d.Dept_Name, N'未分配部门') AS deptName,
       ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo, ISNULL(r.Repast_Name, N'未分类') AS repastName,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Copy, 0)), 0) AS copy,
       ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund" + fromWhere + @"
 GROUP BY d.Dept_No, d.Dept_Name, ISNULL(NULLIF(src.Repast_No, ''), '0'), ISNULL(r.Repast_Name, N'未分类')
 ORDER BY ISNULL(d.Dept_No, ''), repastNo", ps.ToArray());
        foreach (var row in rows)
        {
            if (Text(row["repastNo"]) == "0") row["repastName"] = "未分类";
        }
        var columns = OrderColumns(rows);
        if (columns.Count == 0) columns = LoadRepastColumns(db);
        var summary = SumDict(db, fromWhere, ps);
        data = new { columns, list = rows, summary, includeHistory = query.includeHistory ?? true };
        return null;
    }

    private static string LoadPerson(SqlSession db, ConsumeSummaryQuery query, out object data, out string failCode)
    {
        data = new { };
        failCode = null;
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var keyword = ConsumeBiz.Trim(query.keyword);
        if (keyword.Length == 1) return "人员关键字至少输入 2 个字符";

        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var fromWhere = BaseFrom(db, query, ps);
        if (keyword.Length > 0)
        {
            fromWhere += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No = @kwExact)";
            ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
            ps.Add(SqlSession.P("@kwExact", keyword));
        }

        var personCount = db.ScalarInt("SELECT COUNT(DISTINCT p.Person_ID)" + fromWhere, ps.ToArray());
        if (personCount > MaxPersonRows)
        {
            failCode = "40914";
            return $"符合条件的人员 {personCount} 人，超过单次查询上限 {MaxPersonRows} 人，请加部门或关键字筛选";
        }

        var rows = db.QueryRows(@"
SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       ISNULL(d.Dept_Name, N'未分配部门') AS deptName,
       ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo, ISNULL(r.Repast_Name, N'未分类') AS repastName,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund,
       ISNULL(SUM(CASE WHEN src.Consume_Fund < 0 THEN src.Consume_Fund ELSE 0 END), 0) AS negFund" + fromWhere + @"
 GROUP BY p.Person_ID, p.Person_No, p.Person_Name, d.Dept_Name,
          ISNULL(NULLIF(src.Repast_No, ''), '0'), ISNULL(r.Repast_Name, N'未分类')", ps.ToArray());

        var persons = rows.GroupBy(r => ToInt(r["personId"]))
            .Select(g => new
            {
                personId = g.Key,
                personNo = Text(g.First()["personNo"]),
                personName = Text(g.First()["personName"]),
                deptName = Text(g.First()["deptName"]),
                fund = g.Sum(x => ToDecimal(x["fund"])),
                neg = g.Sum(x => ToDecimal(x["negFund"])),
                rows = g.ToList(),
            })
            .Where(x => !query.onlyReversal || x.neg < 0)
            .OrderByDescending(x => x.fund)
            .ToList();

        var page = query.page < 1 ? 1 : query.page;
        var pageSize = (query.pageSize == 20 || query.pageSize == 50 || query.pageSize == 100 || query.pageSize == 200) ? query.pageSize : 50;
        var paged = persons.Skip((page - 1) * pageSize).Take(pageSize).SelectMany(x => x.rows).ToList();
        var columns = OrderColumns(rows);
        var summary = SumDict(db, fromWhere, ps);

        var rawRows = rows.Where(r => !query.onlyReversal || ToDecimal(r["negFund"]) < 0).ToList();
        var pageSummary = new Dictionary<string, object>
        {
            ["cnt"] = paged.Sum(r => ToInt(r["cnt"])),
            ["fund"] = paged.Sum(r => ToDecimal(r["fund"])),
            ["personCount"] = paged.Select(r => ToInt(r["personId"])).Distinct().Count(),
        };
        var totalSummary = new Dictionary<string, object>
        {
            ["cnt"] = rawRows.Sum(r => ToInt(r["cnt"])),
            ["fund"] = rawRows.Sum(r => ToDecimal(r["fund"])),
            ["personCount"] = persons.Count,
        };
        data = new
        {
            total = persons.Count,
            page,
            pageSize,
            columns,
            list = paged,
            pageSummary,
            summary = totalSummary,
            wholeSummary = summary,
        };
        return null;
    }

    private static string LoadRepastDay(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var fromWhere = BaseFrom(db, query, ps);
        var joins = "";
        var extra = "";
        var sectionNos = ConsumeReportUtil.ParseList(query.sectionNos);
        if (sectionNos.Count > 0) extra += " AND ISNULL(bs.Sect_No, '') IN (" + ConsumeReportUtil.SqlInStrings(sectionNos) + ")";
        var areaNos = ConsumeReportUtil.ParseList(query.areaNos);
        if (areaNos.Count > 0) extra += " AND ISNULL(ba.Area_No, '') IN (" + ConsumeReportUtil.SqlInStrings(areaNos) + ")";

        var rows = db.QueryRows(@"
SELECT CONVERT(varchar(10), src.Consume_Time, 23) AS day,
       ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo, ISNULL(r.Repast_Name, N'未分类') AS repastName,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Copy, 0)), 0) AS copy,
       ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund" + fromWhere + joins + extra + @"
 GROUP BY CONVERT(varchar(10), src.Consume_Time, 23), ISNULL(NULLIF(src.Repast_No, ''), '0'), ISNULL(r.Repast_Name, N'未分类')
 ORDER BY day, repastNo", ps.ToArray());
        var columns = OrderColumns(rows);
        if (columns.Count == 0) columns = LoadRepastColumns(db);
        var summary = SumDict(db, fromWhere + extra, ps);
        var dayCount = rows.Select(r => Text(r["day"])).Distinct().Count();
        data = new { columns, list = rows, summary, dayCount, grain = "repast" };
        return null;
    }

    private static string LoadRepastPerson(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var fromWhere = BaseFrom(db, query, ps);
        var joins = "";
        var extra = "";
        var sectionNos = ConsumeReportUtil.ParseList(query.sectionNos);
        if (sectionNos.Count > 0) extra += " AND ISNULL(bs.Sect_No, '') IN (" + ConsumeReportUtil.SqlInStrings(sectionNos) + ")";
        var areaNos = ConsumeReportUtil.ParseList(query.areaNos);
        if (areaNos.Count > 0) extra += " AND ISNULL(ba.Area_No, '') IN (" + ConsumeReportUtil.SqlInStrings(areaNos) + ")";
        var keyword = ConsumeBiz.Trim(query.keyword);
        if (keyword.Length > 0)
        {
            extra += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw)";
            ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
        }

        var rows = db.QueryRows(@"
SELECT TOP 50000 p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       CONVERT(varchar(10), src.Consume_Time, 23) AS day,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund" + fromWhere + joins + extra + @"
 GROUP BY p.Person_ID, p.Person_No, p.Person_Name, CONVERT(varchar(10), src.Consume_Time, 23)
 ORDER BY day, personNo", ps.ToArray());
        var days = rows.Select(r => Text(r["day"])).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var summary = SumDict(db, fromWhere + extra, ps);
        data = new { columns = days.Select(d => new { day = d }).ToList(), list = rows, summary, grain = "person", dayCount = days.Count };
        return null;
    }

    private static string LoadMoc(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var joins = @"
  JOIN dbo.ST_Moc m ON m.MOC_No = src.MOC_No AND ISNULL(m.MOC_Type, 'MOC') = 'MOC'
  LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
  LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No";
        var fromWhere = BaseFrom(db, query, ps, joins);
        var extra = "";
        var sectionNos = ConsumeReportUtil.ParseList(query.sectionNos);
        if (sectionNos.Count > 0) extra += " AND ISNULL(bs.Sect_No, '') IN (" + ConsumeReportUtil.SqlInStrings(sectionNos) + ")";
        var areaNos = ConsumeReportUtil.ParseList(query.areaNos);
        if (areaNos.Count > 0) extra += " AND ISNULL(ba.Area_No, '') IN (" + ConsumeReportUtil.SqlInStrings(areaNos) + ")";

        var rows = db.QueryRows(@"
SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName,
       ISNULL(s.Sect_Name, N'未归属区域') AS sectionName, ISNULL(a.Area_Name, N'未归属食堂') AS areaName,
       ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo, ISNULL(r.Repast_Name, N'未分类') AS repastName,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Copy, 0)), 0) AS copy,
       ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund" + fromWhere + extra + @"
 GROUP BY m.MOC_No, m.MOC_Name, s.Sect_Name, a.Area_Name, ISNULL(NULLIF(src.Repast_No, ''), '0'), ISNULL(r.Repast_Name, N'未分类')
 ORDER BY m.MOC_No, repastNo", ps.ToArray());

        // 零消费机台：按机台清单补齐占位行并标注“可能离线补传”
        var present = new HashSet<string>(rows.Select(r => Text(r["mocNo"])));
        var machines = db.QueryRows(@"
SELECT m.MOC_No AS mocNo, m.MOC_Name AS mocName,
       ISNULL(s.Sect_Name, N'未归属区域') AS sectionName, ISNULL(a.Area_Name, N'未归属食堂') AS areaName,
       ISNULL(a.Area_No, '') AS areaNo, ISNULL(s.Sect_No, '') AS sectionNo
  FROM dbo.ST_Moc m
  LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
  LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
 WHERE ISNULL(m.MOC_Type, 'MOC') = 'MOC' ORDER BY m.MOC_No");
        foreach (var machine in machines)
        {
            var no = Text(machine["mocNo"]);
            if (present.Contains(no)) continue;
            if (areaNos.Count > 0 && !areaNos.Contains(Text(machine["areaNo"]))) continue;
            if (sectionNos.Count > 0 && !sectionNos.Contains(Text(machine["sectionNo"]))) continue;
            rows.Add(new Dictionary<string, object>
            {
                ["mocNo"] = no, ["mocName"] = machine["mocName"], ["sectionName"] = machine["sectionName"],
                ["areaName"] = machine["areaName"], ["repastNo"] = "", ["repastName"] = "",
                ["cnt"] = 0, ["copy"] = 0, ["fund"] = 0m, ["offlineHint"] = "可能离线补传",
            });
        }
        foreach (var row in rows)
        {
            if (!row.ContainsKey("offlineHint")) row["offlineHint"] = null;
        }

        var columns = OrderColumns(rows.Where(r => Text(r["repastNo"]).Length > 0));
        if (columns.Count == 0) columns = LoadRepastColumns(db);
        var summary = SumDict(db, fromWhere + extra, ps);
        data = new { columns, list = rows, summary, dimension = "moc" };
        return null;
    }

    private static string LoadSection(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var joins = @"
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = src.MOC_No AND ISNULL(m.MOC_Type, 'MOC') = 'MOC'
  LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
  LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No";
        var fromWhere = BaseFrom(db, query, ps, joins);
        var extra = "";
        var sectionNos = ConsumeReportUtil.ParseList(query.sectionNos);
        if (sectionNos.Count > 0) extra += " AND ISNULL(bs.Sect_No, '0') IN (" + ConsumeReportUtil.SqlInStrings(sectionNos) + ")";
        var areaNos = ConsumeReportUtil.ParseList(query.areaNos);
        if (areaNos.Count > 0) extra += " AND ISNULL(ba.Area_No, '0') IN (" + ConsumeReportUtil.SqlInStrings(areaNos) + ")";

        var rows = db.QueryRows(@"
SELECT ISNULL(s.Sect_No, '0') AS sectionNo, ISNULL(s.Sect_Name, N'未归属区域') AS sectionName,
       ISNULL(a.Area_No, '0') AS areaNo, ISNULL(a.Area_Name, N'未归属食堂') AS areaName,
       ISNULL(NULLIF(src.Repast_No, ''), '0') AS repastNo, ISNULL(r.Repast_Name, N'未分类') AS repastName,
       COUNT(1) AS cnt, ISNULL(SUM(ISNULL(src.Consume_Copy, 0)), 0) AS copy,
       ISNULL(SUM(ISNULL(src.Consume_Fund, 0)), 0) AS fund" + fromWhere + extra + @"
 GROUP BY ISNULL(s.Sect_No, '0'), ISNULL(s.Sect_Name, N'未归属区域'), ISNULL(a.Area_No, '0'), ISNULL(a.Area_Name, N'未归属食堂'),
          ISNULL(NULLIF(src.Repast_No, ''), '0'), ISNULL(r.Repast_Name, N'未分类')
 ORDER BY areaNo, repastNo", ps.ToArray());
        var columns = OrderColumns(rows);
        if (columns.Count == 0) columns = LoadRepastColumns(db);
        var summary = SumDict(db, fromWhere + extra, ps);
        data = new { columns, list = rows, summary, dimension = "section" };
        return null;
    }

    private static string LoadWare(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var includeHistory = query.includeHistory ?? true;
        var hasHistDetail = includeHistory
            && db.ScalarInt("SELECT CASE WHEN OBJECT_ID(N'dbo.XF_ConsumeHistory', N'U') IS NULL OR OBJECT_ID(N'dbo.XF_ConsumeDetailHistory', N'U') IS NULL THEN 0 ELSE 1 END") > 0;
        // 明细关联口径与 ConsumeFlow.Details 一致：终端明细 order_no = 主表 COM_No；BS 补录 order_no = 'BS:'+主表 ID_KEY。
        // 没有明细但主表 Ware_ID>0 时视为只有一个菜品，按主表补一行。
        var detailSrc = @"(SELECT d.ware_id, d.ware_copies, d.ware_funds, c.Consume_Time, c.Repast_No, c.MOC_No, c.Person_ID, c.System_No
  FROM dbo.XF_ConsumeDetail d JOIN dbo.XF_Consume c ON d.person_id = c.Person_ID
   AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20)))
 WHERE c.Consume_Time >= @bgn AND c.Consume_Time <= @end AND ISNULL(c.System_No, 'SF') = 'SF'
 UNION ALL
SELECT c.Ware_ID AS ware_id,
       CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0 THEN c.Consume_Copy
            WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -1 ELSE 1 END AS ware_copies,
       c.Consume_Fund AS ware_funds, c.Consume_Time, c.Repast_No, c.MOC_No, c.Person_ID, c.System_No
  FROM dbo.XF_Consume c
 WHERE c.Consume_Time >= @bgn AND c.Consume_Time <= @end AND ISNULL(c.System_No, 'SF') = 'SF'
   AND ISNULL(c.Ware_ID, 0) > 0
   AND NOT EXISTS (SELECT 1 FROM dbo.XF_ConsumeDetail d WHERE d.person_id = c.Person_ID
       AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20))))";
        if (hasHistDetail)
            detailSrc += @" UNION ALL
SELECT d.ware_id, d.ware_copies, d.ware_funds, c.Consume_Time, c.Repast_No, c.MOC_No, c.Person_ID, c.System_No
  FROM dbo.XF_ConsumeDetailHistory d JOIN dbo.XF_ConsumeHistory c ON d.person_id = c.Person_ID
   AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20)))
 WHERE c.Consume_Time >= @bgn AND c.Consume_Time <= @end AND ISNULL(c.System_No, 'SF') = 'SF'
 UNION ALL
SELECT c.Ware_ID AS ware_id,
       CASE WHEN ISNULL(c.Consume_Copy, 0) <> 0 THEN c.Consume_Copy
            WHEN ISNULL(c.Consume_Fund, 0) < 0 THEN -1 ELSE 1 END AS ware_copies,
       c.Consume_Fund AS ware_funds, c.Consume_Time, c.Repast_No, c.MOC_No, c.Person_ID, c.System_No
  FROM dbo.XF_ConsumeHistory c
 WHERE c.Consume_Time >= @bgn AND c.Consume_Time <= @end AND ISNULL(c.System_No, 'SF') = 'SF'
   AND ISNULL(c.Ware_ID, 0) > 0
   AND NOT EXISTS (SELECT 1 FROM dbo.XF_ConsumeDetailHistory d WHERE d.person_id = c.Person_ID
       AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20))))";
        detailSrc += ") sd";

        var sql = @"
  FROM " + detailSrc + @"
  JOIN dbo.ST_Person p ON p.Person_ID = sd.Person_ID AND ISNULL(p.Is_Del, 0) = 0
  JOIN dbo.ST_Card cd ON cd.Person_ID = p.Person_ID
  LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = sd.ware_id
  LEFT JOIN dbo.XF_WareType t ON t.Type_No = w.Ware_Type
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = sd.MOC_No
  LEFT JOIN dbo.XF_Area a ON a.Area_No = m.Area_No
  LEFT JOIN dbo.XF_Section s ON s.Sect_No = a.Sect_No
 WHERE 1 = 1
   AND EXISTS (SELECT 1 FROM dbo.ST_SubSysRight sr WHERE sr.Person_ID = p.Person_ID AND sr.System_No = 'SF')";
        if (!string.IsNullOrWhiteSpace(query.deptNo))
        {
            sql += " AND EXISTS (SELECT 1 FROM dbo.ST_Department dd WHERE dd.Dept_ID = p.Dept_ID AND dd.Dept_No LIKE @deptLike)";
            ps.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
        }
        var deptIds = ConsumeReportUtil.ParseInts(query.deptIds);
        if (deptIds.Count > 0) sql += " AND p.Dept_ID IN (" + ConsumeReportUtil.SqlInInts(deptIds) + ")";
        var repastNos = ConsumeReportUtil.ParseList(query.repastNos);
        if (repastNos.Count > 0) sql += " AND ISNULL(NULLIF(sd.Repast_No, ''), '0') IN (" + ConsumeReportUtil.SqlInStrings(repastNos) + ")";
        var mocNos = ConsumeReportUtil.ParseList(query.mocNos);
        if (!string.IsNullOrWhiteSpace(query.mocNo)) mocNos.Add(ConsumeBiz.Trim(query.mocNo));
        if (mocNos.Count > 0) sql += " AND sd.MOC_No IN (" + ConsumeReportUtil.SqlInStrings(mocNos.Distinct()) + ")";
        var sectionNos = ConsumeReportUtil.ParseList(query.sectionNos);
        if (sectionNos.Count > 0) sql += " AND ISNULL(s.Sect_No, '0') IN (" + ConsumeReportUtil.SqlInStrings(sectionNos) + ")";
        var areaNos = ConsumeReportUtil.ParseList(query.areaNos);
        if (areaNos.Count > 0) sql += " AND ISNULL(a.Area_No, '0') IN (" + ConsumeReportUtil.SqlInStrings(areaNos) + ")";
        var wareTypes = ConsumeReportUtil.ParseList(query.wareTypes);
        if (wareTypes.Count > 0) sql += " AND ISNULL(w.Ware_Type, '') IN (" + ConsumeReportUtil.SqlInStrings(wareTypes) + ")";
        var keyword = ConsumeBiz.Trim(query.keyword);
        if (keyword.Length > 0)
        {
            sql += " AND (w.Ware_No LIKE @kw OR w.Ware_Name LIKE @kw)";
            ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
        }

        var rows = db.QueryRows(@"
SELECT ISNULL(w.Ware_ID, sd.ware_id) AS wareId, ISNULL(w.Ware_No, '') AS wareNo,
       ISNULL(w.Ware_Name, N'已删除品种') AS wareName, ISNULL(t.Type_Name, N'未分类') AS typeName,
       ISNULL(w.Ware_Unit, '') AS unitName,
       ISNULL(SUM(ISNULL(sd.ware_copies, 0)), 0) AS copy, COUNT(1) AS cnt,
       ISNULL(SUM(ISNULL(sd.ware_funds, 0)), 0) AS fund" + sql + @"
 GROUP BY ISNULL(w.Ware_ID, sd.ware_id), w.Ware_No, w.Ware_Name, t.Type_Name, w.Ware_Unit
 ORDER BY fund DESC", ps.ToArray());

        var totalFund = rows.Sum(r => ToDecimal(r["fund"]));
        var totalCopy = rows.Sum(r => ToDecimal(r["copy"]));
        foreach (var row in rows)
        {
            var copy = ToDecimal(row["copy"]);
            var fund = ToDecimal(row["fund"]);
            row["avgPrice"] = copy > 0 ? Math.Round(fund / copy, 2) : 0m;
            row["ratio"] = totalFund > 0 ? Math.Round(fund / totalFund, 4) : 0m;
        }
        var sort = (query.sort ?? string.Empty).Trim().ToLowerInvariant();
        if (sort == "copy_desc") rows = rows.OrderByDescending(r => ToDecimal(r["copy"])).ToList();
        else if (sort == "avgprice_desc") rows = rows.OrderByDescending(r => ToDecimal(r["avgPrice"])).ToList();
        else if (sort == "avgprice_asc") rows = rows.OrderBy(r => ToDecimal(r["avgPrice"])).ToList();

        // V5404 差异：无品种明细的消费（按金额扣款/记次模式）；主表 Ware_ID>0 已按单菜品计入上表，不再算无明细
        var without = db.QuerySingleRow(@"
SELECT COUNT(1) AS cnt, ISNULL(SUM(ISNULL(c.Consume_Fund, 0)), 0) AS fund
  FROM dbo.XF_Consume c
 WHERE c.Consume_Time >= @bgn AND c.Consume_Time <= @end AND ISNULL(c.System_No, 'SF') = 'SF'
   AND ISNULL(c.Ware_ID, 0) <= 0
   AND NOT EXISTS (SELECT 1 FROM dbo.XF_ConsumeDetail d WHERE d.person_id = c.Person_ID
       AND ((ISNULL(c.COM_No, '') <> '' AND d.order_no = c.COM_No) OR d.order_no = 'BS:' + CAST(c.ID_KEY AS varchar(20))))
   AND EXISTS (SELECT 1 FROM dbo.ST_Person p JOIN dbo.ST_Card cd ON cd.Person_ID = p.Person_ID
                WHERE p.Person_ID = c.Person_ID AND ISNULL(p.Is_Del, 0) = 0)", ps.ToArray());

        data = new
        {
            list = rows,
            summary = new
            {
                copy = totalCopy,
                cnt = rows.Sum(r => ToInt(r["cnt"])),
                fund = totalFund,
            },
            withoutDetail = without ?? new Dictionary<string, object>(),
            historyDetailAvailable = hasHistDetail || !includeHistory,
        };
        return null;
    }

    private static string LoadQrcode(SqlSession db, ConsumeSummaryQuery query, out object data)
    {
        data = new { };
        var error = CheckRange(query, out var bgn, out var end);
        if (error != null) return error;
        var ps = new List<SqlParameter> { SqlSession.P("@bgn", bgn), SqlSession.P("@end", end) };
        var dimension = string.Equals(query.dimension, "moc", StringComparison.OrdinalIgnoreCase) ? "moc" : "day";
        var mocNos = ConsumeReportUtil.ParseList(query.mocNos);
        if (!string.IsNullOrWhiteSpace(query.mocNo)) mocNos.Add(ConsumeBiz.Trim(query.mocNo));
        var mocFilter = mocNos.Count > 0 ? " AND q.Moc_No IN (" + ConsumeReportUtil.SqlInStrings(mocNos.Distinct()) + ")" : "";

        List<Dictionary<string, object>> rows;
        if (dimension == "moc")
        {
            rows = db.QueryRows(@"
SELECT q.Moc_No AS mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(q.Moc_No, '')) AS mocName,
       SUM(CASE WHEN q.Pay_state = 1 THEN 1 ELSE 0 END) AS succCnt,
       ISNULL(SUM(CASE WHEN q.Pay_state = 1 THEN ISNULL(q.Consume_Fund, 0) ELSE 0 END), 0) AS succFund,
       SUM(CASE WHEN q.Pay_state = 2 THEN 1 ELSE 0 END) AS failCnt,
       SUM(CASE WHEN q.Pay_state = 3 THEN 1 ELSE 0 END) AS timeoutCnt,
       SUM(CASE WHEN q.Pay_state NOT IN (1, 2, 3) THEN 1 ELSE 0 END) AS otherCnt
  FROM dbo.XF_PayRecord q
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = q.Moc_No
 WHERE q.Consume_Time >= @bgn AND q.Consume_Time <= @end" + mocFilter + @"
 GROUP BY q.Moc_No, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(q.Moc_No, ''))
 ORDER BY q.Moc_No", ps.ToArray());
        }
        else
        {
            rows = db.QueryRows(@"
SELECT CONVERT(varchar(10), q.Consume_Time, 23) AS day,
       SUM(CASE WHEN q.Pay_state = 1 THEN 1 ELSE 0 END) AS succCnt,
       ISNULL(SUM(CASE WHEN q.Pay_state = 1 THEN ISNULL(q.Consume_Fund, 0) ELSE 0 END), 0) AS succFund,
       SUM(CASE WHEN q.Pay_state = 2 THEN 1 ELSE 0 END) AS failCnt,
       SUM(CASE WHEN q.Pay_state = 3 THEN 1 ELSE 0 END) AS timeoutCnt,
       SUM(CASE WHEN q.Pay_state NOT IN (1, 2, 3) THEN 1 ELSE 0 END) AS otherCnt
  FROM dbo.XF_PayRecord q
 WHERE q.Consume_Time >= @bgn AND q.Consume_Time <= @end" + mocFilter + @"
 GROUP BY CONVERT(varchar(10), q.Consume_Time, 23)
 ORDER BY day", ps.ToArray());
        }

        foreach (var row in rows)
        {
            var succ = ToDecimal(row["succCnt"]);
            var fail = ToDecimal(row["failCnt"]);
            var timeout = ToDecimal(row["timeoutCnt"]);
            var denom = succ + fail;
            var denomAll = denom + timeout;
            row["successRate"] = denom > 0 ? Math.Round(succ / denom, 4) : 0m;
            row["successRateWithTimeout"] = denomAll > 0 ? Math.Round(succ / denomAll, 4) : 0m;
            row["totalCnt"] = succ + fail + timeout + ToDecimal(row["otherCnt"]);
        }

        var succCnt = rows.Sum(r => ToDecimal(r["succCnt"]));
        var failCnt = rows.Sum(r => ToDecimal(r["failCnt"]));
        var timeoutCnt = rows.Sum(r => ToDecimal(r["timeoutCnt"]));
        var otherCnt = rows.Sum(r => ToDecimal(r["otherCnt"]));
        var succFund = rows.Sum(r => ToDecimal(r["succFund"]));
        var allDenom = succCnt + failCnt;
        var allDenomAll = allDenom + timeoutCnt;
        var warning = otherCnt > 0 ? $"存在未知支付状态 {otherCnt:0.##} 笔，请确认支付平台状态码是否有新增取值" : null;

        data = new
        {
            dimension,
            list = rows,
            summary = new
            {
                succCnt, succFund, failCnt, timeoutCnt, otherCnt,
                successRate = allDenom > 0 ? Math.Round(succCnt / allDenom, 4) : 0m,
                successRateWithTimeout = allDenomAll > 0 ? Math.Round(succCnt / allDenomAll, 4) : 0m,
                unknownWarning = warning,
            },
            includeHistory = false,
        };
        return null;
    }

    /* ==================== 导出 ==================== */

    private IHttpActionResult SummaryExport(string kind, ConsumeSummaryQuery query, string reportName, string reportKey)
    {
        var db = SqlAccess.Open();
        try
        {
            // 先试算行数：汇总同步阈值 5000 行，超出转异步任务（BS_ReportJob）
            var probe = BuildExportRows(db, kind, query, out var probeCount, out _);
            if (probe.Error != null) return BsApi.BadRequest(probe.Error);
            if (probeCount > SyncLimit)
            {
                var jobNo = ConsumeReportJobService.Start(db, reportKey, reportName, CurrentUser, query,
                    jobDb => BuildExportFile(jobDb, kind, query));
                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "BS_ReportJob", null,
                    before: new { kind, from = query.beginTime, to = query.endTime, deptNo = query.deptNo },
                    after: new { jobNo, rows = probeCount, asyncJob = true }, operatorNo: CurrentUser, remark: "导出" + reportName);
                return BsApi.Ok(new { jobNo, estimatedRows = probeCount, status = 0, asyncJob = true });
            }
            var file = BuildExportFile(db, kind, query);
            ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "BS_ReportJob", null,
                before: new
                {
                    kind, from = query.beginTime, to = query.endTime, deptNo = query.deptNo,
                    repastNos = query.repastNos, mocNos = query.mocNos, keyword = query.keyword,
                },
                after: new { rows = probeCount, report = reportName }, operatorNo: CurrentUser, remark: "导出" + reportName);
            return ResponseMessage(BsConsumeFile.Content(file.bytes, "text/csv", file.fileName));
        }
        finally { db.Dispose(); }
    }

    private static ConsumeReportJobResult BuildExportFile(SqlSession db, string kind, ConsumeSummaryQuery query)
    {
        var built = BuildExportRows(db, kind, query, out _, out var rowCount);
        if (built.Error != null) throw new InvalidOperationException(built.Error);
        var bytes = ConsumeReportUtil.BuildCsv(built.Headers, built.Lines);
        var names = new Dictionary<string, string>
        {
            ["dept"] = "部门餐别汇总表", ["person"] = "人员餐别汇总表", ["repastDay"] = "餐别日报表",
            ["repastPerson"] = "人员餐别日报表", ["moc"] = "机台餐别汇总表", ["section"] = "食堂餐别汇总表",
            ["ware"] = "品种消费汇总表", ["qrcode"] = "二维码消费汇总表",
        };
        var name = names.TryGetValue(kind, out var n) ? n : "汇总报表";
        return new ConsumeReportJobResult { fileName = name + "_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv", bytes = bytes };
    }

    private sealed class ExportRows
    {
        public string Error;
        public List<string> Headers = new List<string>();
        public List<string[]> Lines = new List<string[]>();
    }

    private static ExportRows BuildExportRows(SqlSession db, string kind, ConsumeSummaryQuery query, out int rowCount, out int dummy)
    {
        dummy = 0;
        var result = new ExportRows();
        switch (kind)
        {
            case "dept":
            {
                var error = LoadDept(db, query, out var data);
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                result.Headers.AddRange(new[] { "部门编号", "部门名称", "餐别编号", "餐别名称", "笔数", "份数", "金额" });
                foreach (var r in list)
                    result.Lines.Add(new[] { Txt(r, "deptNo"), Txt(r, "deptName"), Txt(r, "repastNo"), Txt(r, "repastName"), Txt(r, "cnt"), Txt(r, "copy"), Money(r, "fund") });
                var sumDict = (Dictionary<string, object>)GetSummary(data);
                result.Lines.Add(new[] { "合计", "", "", "", Txt(sumDict, "cnt"), Txt(sumDict, "copy"), Money(sumDict, "fund") });
                break;
            }
            case "person":
            {
                var error = LoadPerson(db, query, out var data, out _);
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                result.Headers.AddRange(new[] { "工号", "姓名", "部门", "餐别编号", "餐别名称", "笔数", "金额" });
                foreach (var r in list)
                    result.Lines.Add(new[] { Txt(r, "personNo"), Txt(r, "personName"), Txt(r, "deptName"), Txt(r, "repastNo"), Txt(r, "repastName"), Txt(r, "cnt"), Money(r, "fund") });
                break;
            }
            case "repastDay":
            case "repastPerson":
            {
                object data;
                int page = query.page, size = query.pageSize;
                query.page = 1; query.pageSize = 50000;
                var error = kind == "repastPerson" ? LoadRepastPerson(db, query, out data) : LoadRepastDay(db, query, out data);
                query.page = page; query.pageSize = size;
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                if (kind == "repastPerson")
                {
                    result.Headers.AddRange(new[] { "日期", "人员编号", "工号", "姓名", "笔数", "金额" });
                    foreach (var r in list.Take(50000))
                        result.Lines.Add(new[] { Txt(r, "day"), Txt(r, "personNo"), Txt(r, "personNo"), Txt(r, "personName"), Txt(r, "cnt"), Money(r, "fund") });
                }
                else
                {
                    result.Headers.AddRange(new[] { "日期", "餐别编号", "餐别名称", "笔数", "份数", "金额" });
                    foreach (var r in list)
                        result.Lines.Add(new[] { Txt(r, "day"), Txt(r, "repastNo"), Txt(r, "repastName"), Txt(r, "cnt"), Txt(r, "copy"), Money(r, "fund") });
                }
                break;
            }
            case "moc":
            case "section":
            {
                object data;
                var error = kind == "section" ? LoadSection(db, query, out data) : LoadMoc(db, query, out data);
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                result.Headers.AddRange(kind == "section"
                    ? new[] { "区域编号", "区域名称", "食堂编号", "食堂名称", "餐别编号", "餐别名称", "笔数", "份数", "金额" }
                    : new[] { "机台号", "机台名称", "区域", "食堂", "餐别编号", "餐别名称", "笔数", "份数", "金额", "提示" });
                foreach (var r in list)
                {
                    if (Txt(r, "repastNo").Length == 0 && ToInt(r["cnt"]) == 0) continue;
                    result.Lines.Add(kind == "section"
                        ? new[] { Txt(r, "sectionNo"), Txt(r, "sectionName"), Txt(r, "areaNo"), Txt(r, "areaName"), Txt(r, "repastNo"), Txt(r, "repastName"), Txt(r, "cnt"), Txt(r, "copy"), Money(r, "fund") }
                        : new[] { Txt(r, "mocNo"), Txt(r, "mocName"), Txt(r, "sectionName"), Txt(r, "areaName"), Txt(r, "repastNo"), Txt(r, "repastName"), Txt(r, "cnt"), Txt(r, "copy"), Money(r, "fund"), Txt(r, "offlineHint") });
                }
                break;
            }
            case "ware":
            {
                var error = LoadWare(db, query, out var data);
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                result.Headers.AddRange(new[] { "品种编号", "品种名称", "类别", "单位", "销量", "消费次数", "金额", "均价", "占比" });
                foreach (var r in list)
                    result.Lines.Add(new[] { Txt(r, "wareNo"), Txt(r, "wareName"), Txt(r, "typeName"), Txt(r, "unitName"), Txt(r, "copy"), Txt(r, "cnt"), Money(r, "fund"), Money(r, "avgPrice"), Txt(r, "ratio") });
                break;
            }
            case "qrcode":
            {
                var error = LoadQrcode(db, query, out var data);
                if (error != null) { result.Error = error; rowCount = 0; return result; }
                var list = (List<Dictionary<string, object>>)data.GetType().GetProperty("list").GetValue(data);
                result.Headers.AddRange(new[] { "日期", "机台号", "机台名称", "成功笔数", "成功金额", "失败笔数", "超时笔数", "其他", "成功率", "含超时成功率" });
                foreach (var r in list)
                    result.Lines.Add(new[]
                    {
                        Txt(r, "day"), Txt(r, "mocNo"), Txt(r, "mocName"), Txt(r, "succCnt"), Money(r, "succFund"),
                        Txt(r, "failCnt"), Txt(r, "timeoutCnt"), Txt(r, "otherCnt"), Txt(r, "successRate"), Txt(r, "successRateWithTimeout"),
                    });
                break;
            }
            default:
                result.Error = "未知报表类型";
                rowCount = 0;
                return result;
        }
        rowCount = result.Lines.Count;
        return result;
    }

    private static object GetSummary(object data)
    {
        var prop = data.GetType().GetProperty("summary");
        return prop?.GetValue(data) ?? new Dictionary<string, object>();
    }


    private static string Txt(Dictionary<string, object> row, string key)
    {
        return row.TryGetValue(key, out var value) ? ConsumeReportUtil.Text(value) : string.Empty;
    }

    private static string Money(Dictionary<string, object> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value == null || value == DBNull.Value) return "0.00";
        try { return Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture); }
        catch { return "0.00"; }
    }

    private static string Text(object value)
    {
        return ConsumeReportUtil.Text(value);
    }

    private static int ToInt(object value)
    {
        if (value == null || value == DBNull.Value) return 0;
        int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
        return result;
    }

    private static decimal ToDecimal(object value)
    {
        if (value == null || value == DBNull.Value) return 0m;
        try { return Convert.ToDecimal(value, CultureInfo.InvariantCulture); }
        catch { return 0m; }
    }
}
}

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
/// 消费管理 - 明细报表（菜单 900231–900235，文档《消费管理-明细报表》15 个接口）。
/// 全程只读：只查 XF_Consume / XF_ConsumeDetail / XF_ConsumeCleanup / XF_ConsumeFake / XF_PayRecord，
/// 唯一的写是导出任务 BS_ReportJob 与导出留痕 BS_BizOpLog(Op_Type=9)。
/// 口径集中在 ConsumeDataType：正常=not between 1 and 4（含 7）、纠错=between 2 and 4、补消费=1。
/// </summary>
[RoutePrefix("api/consume/report")]
    public class BsConsumeReportController : BsConsumeControllerBase
{
    private const int MaxSpanDays = 92;
    private const int MaxExportRows = 200000;
    private const int SyncLimit = 50000;

    private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

    private sealed class ReportSql
    {
        public string Select = string.Empty;
        public string FromWhere = string.Empty;
        public string Order = "consumeTime DESC, idKey DESC";
        public string FundExpr = "ISNULL(c.Consume_Fund, 0)";
        public string CopyExpr = "ISNULL(c.Consume_Copy, 0)";
        public string TimeLenExpr = "ISNULL(c.Consume_TimeLen, 0)";
        public List<SqlParameter> Parameters = new List<SqlParameter>();
        public string Kind = "normal";
    }

    /* ==================== 1. 正常消费明细 ==================== */

    [HttpGet]
        [Route("normal")]
        [BsRequire("consume:report:normal")]
    public IHttpActionResult NormalList([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            return Paged(db, "normal", query);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("normal/{idKey:long}/details")]
        [BsRequire("consume:report:drive")]
    public IHttpActionResult NormalDetails(long idKey)
    {
        var db = SqlAccess.Open();
        try
        {
            var exists = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume WHERE ID_KEY = @id", SqlSession.P("@id", idKey));
            if (exists == 0) return BsApi.NotFound("流水不存在或已归档");
            return BsApi.Ok(new { idKey, items = ConsumeFlow.Details(db, idKey) });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("normal/export")]
        [BsRequire("consume:report:export")]
    public IHttpActionResult NormalExport(ConsumeReportQuery query)
    {
        return DoExport("normal", query, "正常消费明细表", "consume.report.normal");
    }

    /* ==================== 2. 纠错与补消费明细 ==================== */

    [HttpGet]
        [Route("correction")]
        [BsRequire("consume:report:correction")]
    public IHttpActionResult CorrectionList([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            var seg = (query.segment ?? string.Empty).Trim().ToLowerInvariant();
            if (seg != "correction" && seg != "manual")
                return BsApi.BadRequest("请选择类型分段（correction 纠错 / manual 补消费），不允许全选");
            return Paged(db, seg == "manual" ? "manual" : "correction", query);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("correction/{idKey:long}/detail")]
        [BsRequire("consume:report:drive")]
    public IHttpActionResult CorrectionDetail(long idKey)
    {
        var db = SqlAccess.Open();
        try
        {
            var q = new ConsumeReportQuery { segment = "correction" };
            var ctx = new ReportSql();
            var seg = "correction";
            var error = BuildBase(db, seg, q, ctx);
            if (error != null) return BsApi.BadRequest(error);
            var row = db.QuerySingleRow("SELECT " + ctx.Select + ctx.FromWhere + " AND c.ID_KEY = @id",
                ctx.Parameters.Concat(new[] { SqlSession.P("@id", idKey) }).ToArray());
            if (row == null) return BsApi.NotFound("流水不存在或不属于纠错/补消费范围");
            MaskRow(row);

            var details = ConsumeFlow.Details(db, idKey);
            var logs = db.QueryRows(@"
SELECT Log_ID AS logId, Trace_ID AS traceId, Op_Type AS opType, Target_Table AS targetTable, Target_ID AS targetId,
       Before_Json AS beforeJson, After_Json AS afterJson, Fund_Delta AS fundDelta, Balance_After AS balanceAfter,
       Result AS result, Error_Code AS errorCode, Error_Msg AS errorMsg, Operator AS operatorNo, Op_Time AS opTime, Remark AS remark
  FROM dbo.BS_BizOpLog
 WHERE (Target_Table = 'XF_Consume' AND Target_ID = @id) OR After_Json LIKE @newId
 ORDER BY Log_ID", SqlSession.P("@id", idKey), SqlSession.P("@newId", "%\"newId\":" + idKey + "%"));

            return BsApi.Ok(new { row, details, logs, hasTrace = logs.Count > 0 });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("correction/export")]
        [BsRequire("consume:report:export")]
    public IHttpActionResult CorrectionExport(ConsumeReportQuery query)
    {
        var seg = (query.segment ?? string.Empty).Trim().ToLowerInvariant();
        if (seg != "correction" && seg != "manual")
            return BsApi.BadRequest("导出前必须选定类型分段（纠错 / 补消费）");
        return DoExport(seg == "manual" ? "manual" : "correction", query,
            seg == "manual" ? "补消费明细表" : "纠错明细表",
            seg == "manual" ? "consume.report.manual" : "consume.report.correction");
    }

    /* ==================== 3. 异常消费与假写卡明细 ==================== */

    [HttpGet]
        [Route("abnormal")]
        [BsRequire("consume:report:abnormal")]
    public IHttpActionResult AbnormalList([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            return Paged(db, "cleanup", query);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("abnormal/fake")]
        [BsRequire("consume:report:abnormal")]
    public IHttpActionResult FakeList([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            return Paged(db, "fake", query);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("abnormal/{idKey:long}/raw")]
        [BsRequire("consume:report:drive")]
    public IHttpActionResult AbnormalRaw(long idKey, [FromUri] string source = null)
    {
        var db = SqlAccess.Open();
        try
        {
            var table = string.Equals(source, "fake", StringComparison.OrdinalIgnoreCase) ? "XF_ConsumeFake" : "XF_ConsumeCleanup";
            var row = db.QuerySingleRow("SELECT * FROM dbo." + table + " WHERE ID_KEY = @id", SqlSession.P("@id", idKey));
            if (row == null) return BsApi.NotFound("原始记录不存在");
            return BsApi.Ok(new { source = table, row });
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("abnormal/export")]
        [BsRequire("consume:report:export")]
    public IHttpActionResult AbnormalExport(ConsumeReportQuery query)
    {
        var kind = string.Equals(query.source, "fake", StringComparison.OrdinalIgnoreCase) ? "fake" : "cleanup";
        return DoExport(kind, query, kind == "fake" ? "假写卡消费明细表" : "异常消费明细表",
            kind == "fake" ? "consume.report.fake" : "consume.report.abnormal");
    }

    /* ==================== 4. 时长消费明细 ==================== */

    [HttpGet]
        [Route("time")]
        [BsRequire("consume:report:time")]
    public IHttpActionResult TimeList([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            return Paged(db, "time", query);
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("time/export")]
        [BsRequire("consume:report:export")]
    public IHttpActionResult TimeExport(ConsumeReportQuery query)
    {
        return DoExport("time", query, "时长消费明细表", "consume.report.time");
    }

    /* ==================== 5. 二维码支付日志 ==================== */

    [HttpGet]
        [Route("qrcode-log")]
        [BsRequire("consume:report:qrcodeLog")]
    public IHttpActionResult QrcodeLog([FromUri] ConsumeReportQuery query)
    {
        var db = SqlAccess.Open();
        try
        {
            return Paged(db, "qrcode", query);
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("qrcode-log/{idKey:int}")]
        [BsRequire("consume:report:drive")]
    public IHttpActionResult QrcodeDetail(int idKey)
    {
        var db = SqlAccess.Open();
        try
        {
            var row = db.QuerySingleRow(@"
SELECT q.ID_Key AS idKey, q.Person_id AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
       q.Card_No AS cardNoRaw, q.OrderID AS orderId, q.BarCode AS barCode, q.Consume_Fund AS fund,
       q.Consume_Time AS consumeTime, q.Pay_state AS payState, q.recv_info AS recvInfo,
       q.System_No AS systemNo, q.Consume_Mode AS consumeMode, q.Before_Fund AS beforeFund,
       q.Repast_No AS repastNo, r.Repast_Name AS repastName, q.Ware_ID AS wareId,
       q.Moc_No AS mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(q.Moc_No, '')) AS mocName,
       q.Subsidy_Fund AS subsidyFund, q.pay_type AS payType
  FROM dbo.XF_PayRecord q
  LEFT JOIN dbo.ST_Person p ON p.Person_ID = q.Person_id
  LEFT JOIN dbo.ST_Moc m ON m.MOC_No = q.Moc_No
  LEFT JOIN dbo.SF_Repast r ON r.Repast_No = q.Repast_No
 WHERE q.ID_Key = @id", SqlSession.P("@id", idKey));
            if (row == null) return BsApi.NotFound("支付记录不存在");
            row["payStateName"] = ConsumeDataType.PayStateText(ToInt(row["payState"]));
            var raw = Convert.ToString(row["cardNoRaw"], CultureInfo.InvariantCulture);
            row["cardNo"] = ConsumeReportUtil.MaskCardNo(raw);
            row.Remove("cardNoRaw");
            return BsApi.Ok(row);
        }
        finally { db.Dispose(); }
    }

    [HttpPost]
        [Route("qrcode-log/export")]
        [BsRequire("consume:report:export")]
    public IHttpActionResult QrcodeExport(ConsumeReportQuery query)
    {
        return DoExport("qrcode", query, "二维码支付日志", "consume.report.qrcode");
    }

    /* ==================== 导出任务查询 / 下载 ==================== */

    [HttpGet]
        [Route("jobs/{jobNo}")]
        [BsRequire("consume:report:export", "consume:summary:export")]
    public IHttpActionResult Job(string jobNo)
    {
        var db = SqlAccess.Open();
        try
        {
            var job = ConsumeReportJobService.Get(db, jobNo);
            if (job == null) return BsApi.NotFound("导出任务不存在");
            var status = ToInt(job["status"]);
            return BsApi.Ok(new
            {
                jobNo,
                status,
                statusText = status == 0 ? "排队" : status == 1 ? "生成中" : status == 2 ? "成功" : status == 3 ? "失败" : "取消",
                rowCount = ToInt(job["rowCount"]),
                fileName = job["fileName"],
                errorMsg = job["errorMsg"],
                expireTime = job["expireTime"],
                downloadable = status == 2,
            });
        }
        finally { db.Dispose(); }
    }

    [HttpGet]
        [Route("jobs/{jobNo}/download")]
        [BsRequire("consume:report:export", "consume:summary:export")]
    public IHttpActionResult JobDownload(string jobNo)
    {
        var db = SqlAccess.Open();
        try
        {
            string fileName;
            var bytes = ConsumeReportJobService.ReadFile(db, jobNo, out fileName);
            if (bytes == null) return BsApi.NotFound("导出文件尚未生成或已过期（有效期 2 小时）");
            return ResponseMessage(BsConsumeFile.Content(bytes, "text/csv", fileName));
        }
        finally { db.Dispose(); }
    }

    /* ==================== 查询 / 导出实现 ==================== */

    private IHttpActionResult Paged(SqlSession db, string kind, ConsumeReportQuery query)
    {
        var ctx = new ReportSql();
        var error = BuildBase(db, kind, query, ctx);
        if (error != null) return BsApi.BadRequest(error);

        var page = query.page < 1 ? 1 : query.page;
        var pageSize = (query.pageSize == 50 || query.pageSize == 100 || query.pageSize == 200) ? query.pageSize : 50;
        ApplySort(ctx, query.sort);

        var count = db.ScalarInt("SELECT COUNT(1) " + ctx.FromWhere, ctx.Parameters.ToArray());
        var pagedParams = ctx.Parameters.Concat(new[]
        {
            SqlSession.P("@skip", (page - 1) * pageSize),
            SqlSession.P("@take", pageSize),
        }).ToArray();

        var rows = db.QueryRows(
            "SELECT * FROM (SELECT t.*, ROW_NUMBER() OVER (ORDER BY " + ctx.Order + ") AS __rn FROM (SELECT " +
            ctx.Select + ctx.FromWhere + ") t) x WHERE x.__rn > @skip AND x.__rn <= @skip + @take", pagedParams);

        foreach (var row in rows) NormalizeRow(kind, row, query);

        var sum = db.QuerySingleRow(
            "SELECT COUNT(1) AS cnt, ISNULL(SUM(" + ctx.FundExpr + "), 0) AS fund, " +
            "ISNULL(SUM(CASE WHEN " + ctx.FundExpr + " > 0 THEN " + ctx.FundExpr + " ELSE 0 END), 0) AS posFund, " +
            "ISNULL(SUM(CASE WHEN " + ctx.FundExpr + " < 0 THEN " + ctx.FundExpr + " ELSE 0 END), 0) AS negFund, " +
            "ISNULL(SUM(" + ctx.CopyExpr + "), 0) AS copy, ISNULL(SUM(" + ctx.TimeLenExpr + "), 0) AS timeLen " +
            ctx.FromWhere, ctx.Parameters.ToArray());

        var summary = new Dictionary<string, object>();
        if (sum != null)
        {
            foreach (var key in sum.Keys) summary[key] = sum[key];
            if (kind == "time")
            {
                var totalFund = Convert.ToDecimal(sum["fund"] ?? 0m, CultureInfo.InvariantCulture);
                var totalLen = Convert.ToDouble(sum["timeLen"] ?? 0d, CultureInfo.InvariantCulture);
                summary["avgFundPerUnit"] = totalLen > 0 ? Math.Round(totalFund / Convert.ToDecimal(totalLen), 4) : 0m;
            }
        }

        System.Web.HttpContext.Current.Response.AddHeader("X-Dataset-Count", count.ToString(CultureInfo.InvariantCulture));
        return BsApi.Ok(new { total = count, page, pageSize, items = rows, summary });
    }

    private IHttpActionResult DoExport(string kind, ConsumeReportQuery query, string reportName, string reportKey)
    {
        var db = SqlAccess.Open();
        try
        {
            var ctx = new ReportSql();
            var error = BuildBase(db, kind, query, ctx);
            if (error != null) return BsApi.BadRequest(error);

            var count = db.ScalarInt("SELECT COUNT(1) " + ctx.FromWhere, ctx.Parameters.ToArray());
            if (count > MaxExportRows)
                return BsApi.Fail(HttpStatusCode.Conflict, "40911", $"数据量 {count} 行，超过导出上限 {MaxExportRows} 行，请缩小时间范围");

            if (count > SyncLimit)
            {
                var jobNo = ConsumeReportJobService.Start(db, reportKey, reportName, CurrentUser, query,
                    jobDb =>
                    {
                        string asyncName;
                        int asyncRows;
                        var asyncBytes = BuildExportFile(jobDb, kind, query, out asyncName, out asyncRows);
                        return new ConsumeReportJobResult { fileName = asyncName, bytes = asyncBytes };
                    });
                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "BS_ReportJob", null,
                    before: new { from = query.beginTime, to = query.endTime, deptNo = query.deptNo, segment = query.segment },
                    after: new { jobNo, rows = count, asyncJob = true }, operatorNo: CurrentUser, remark: "导出" + reportName);
                return BsApi.Ok(new { jobNo, estimatedRows = count, status = 0, asyncJob = true, fileName = (string)null });
            }

            string fileName;
            int rows;
            var bytes = BuildExportFile(db, kind, query, out fileName, out rows);
            ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "XF_Consume", null,
                before: new
                {
                    from = query.beginTime, to = query.endTime, deptNo = query.deptNo, keyword = query.keyword,
                    segment = query.segment, source = query.source, payState = query.payState,
                },
                after: new { rows, report = reportName, masked = true }, operatorNo: CurrentUser, remark: "导出" + reportName);
            return ResponseMessage(BsConsumeFile.Content(bytes, "text/csv", fileName));
        }
        finally { db.Dispose(); }
    }

    private static byte[] BuildExportFile(SqlSession db, string kind, ConsumeReportQuery query,
        out string fileName, out int rowCount)
    {
        var ctx = new ReportSql();
        var error = BuildBase(db, kind, query, ctx);
        if (error != null) throw new InvalidOperationException(error);
        ApplySort(ctx, query.sort);

        var rows = db.QueryRows("SELECT TOP " + (MaxExportRows + 1) + " " + ctx.Select + ctx.FromWhere + " ORDER BY " + ctx.Order,
            ctx.Parameters.ToArray());
        rowCount = rows.Count;
        foreach (var row in rows) NormalizeRow(kind, row, query);

        var headers = new List<string>();
        var lines = new List<string[]>();
        if (kind == "normal" || kind == "correction" || kind == "manual")
        {
            headers.AddRange(kind == "normal"
                ? new[] { "流水号", "消费时间", "人员编号", "姓名", "部门", "卡号", "机号", "机名", "餐别", "模式", "金额", "份数", "时长", "用量", "卡余额", "类型", "上传时间" }
                : new[] { "流水号", "消费时间", "人员编号", "姓名", "部门", "卡号", "机号", "机名", "餐别", "模式", "金额", "份数", "时长", "类型", "来源", "操作人", "备注" });
            foreach (var r in rows)
            {
                lines.Add(kind == "normal"
                    ? new[]
                    {
                        Row(r, "idKey"), Row(r, "consumeTime"), Row(r, "personNo"), Row(r, "personName"), Row(r, "deptName"),
                        Row(r, "cardNo"), Row(r, "mocNo"), Row(r, "mocName"), Row(r, "repastName"),
                        Row(r, "modeName"), Money(r, "fund"), Row(r, "copy"), Row(r, "timeLen"), Row(r, "capacity"),
                        Money(r, "cardBalance"), Row(r, "dataTypeName"), Row(r, "downloadTime"),
                    }
                    : new[]
                    {
                        Row(r, "idKey"), Row(r, "consumeTime"), Row(r, "personNo"), Row(r, "personName"), Row(r, "deptName"),
                        Row(r, "cardNo"), Row(r, "mocNo"), Row(r, "mocName"), Row(r, "repastName"),
                        Row(r, "modeName"), Money(r, "fund"), Row(r, "copy"), Row(r, "timeLen"),
                        Row(r, "dataTypeName"), Row(r, "bizTypeName"), Row(r, "opUser"), Row(r, "remark"),
                    });
            }
        }
        else if (kind == "cleanup" || kind == "fake")
        {
            var isFake = kind == "fake";
            headers.AddRange(isFake
                ? new[] { "记录号", "卡号", "人员编号", "姓名", "部门", "消费时间", "金额", "份数", "用量", "商品号", "机号", "机名", "卡余额", "写卡前余额", "匹配时间", "类型", "上传时间" }
                : new[] { "记录号", "卡号", "人员编号", "姓名", "部门", "消费时间", "金额", "份数", "用量", "商品号", "机号", "机名", "卡余额", "类型", "上传时间", "备注" });
            foreach (var r in rows)
            {
                lines.Add(isFake
                    ? new[]
                    {
                        Row(r, "idKey"), Row(r, "cardNo"), Row(r, "personNo"), Row(r, "personName"), Row(r, "deptName"),
                        Row(r, "consumeTime"), Money(r, "fund"), Row(r, "copy"), Row(r, "capacity"), Row(r, "wareId"),
                        Row(r, "mocNo"), Row(r, "mocName"), Money(r, "cardBalance"), Money(r, "beforeFund"),
                        Row(r, "matchingTime"), Row(r, "dataTypeName"), Row(r, "downloadTime"),
                    }
                    : new[]
                    {
                        Row(r, "idKey"), Row(r, "cardNo"), Row(r, "personNo"), Row(r, "personName"), Row(r, "deptName"),
                        Row(r, "consumeTime"), Money(r, "fund"), Row(r, "copy"), Row(r, "capacity"), Row(r, "wareId"),
                        Row(r, "mocNo"), Row(r, "mocName"), Money(r, "cardBalance"), Row(r, "dataTypeName"),
                        Row(r, "downloadTime"), Row(r, "remark"),
                    });
            }
        }
        else if (kind == "time")
        {
            headers.AddRange(new[] { "流水号", "消费时间", "人员编号", "姓名", "部门", "卡号", "机号", "餐别", "时长(分钟)", "单价", "金额", "结算状态", "计价一致", "上传时间" });
            foreach (var r in rows)
            {
                lines.Add(new[]
                {
                    Row(r, "idKey"), Row(r, "consumeTime"), Row(r, "personNo"), Row(r, "personName"), Row(r, "deptName"),
                    Row(r, "cardNo"), Row(r, "mocNo"), Row(r, "repastName"), Row(r, "timeLen"), Money(r, "unitPrice"),
                    Money(r, "fund"), Row(r, "settleStateName"), Row(r, "priceMismatch") == "1" ? "不一致" : "一致",
                    Row(r, "downloadTime"),
                });
            }
        }
        else
        {
            headers.AddRange(new[] { "记录号", "消费时间", "人员编号", "姓名", "卡号", "订单号", "机号", "机名", "餐别", "金额", "补贴", "支付状态", "支付类型", "返回信息" });
            foreach (var r in rows)
            {
                var recv = Row(r, "recvInfo");
                if (!query.fullRecv && recv.Length > 200) recv = recv.Substring(0, 200);
                lines.Add(new[]
                {
                    Row(r, "idKey"), Row(r, "consumeTime"), Row(r, "personNo"), Row(r, "personName"), Row(r, "cardNo"),
                    Row(r, "orderId"), Row(r, "mocNo"), Row(r, "mocName"), Row(r, "repastName"), Money(r, "fund"),
                    Money(r, "subsidyFund"), Row(r, "payStateName"), Row(r, "payType"), recv,
                });
            }
        }

        var bytes = ConsumeReportUtil.BuildCsv(headers, lines);
        var reportTitles = new Dictionary<string, string>
        {
            ["normal"] = "正常消费明细表", ["correction"] = "纠错明细表", ["manual"] = "补消费明细表",
            ["cleanup"] = "异常消费明细表", ["fake"] = "假写卡消费明细表", ["time"] = "时长消费明细表", ["qrcode"] = "二维码支付日志",
        };
        var reportName = reportTitles.TryGetValue(kind, out var title) ? title : "明细报表";
        fileName = reportName + "_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv";
        return bytes;
    }

    /// <summary>构建基础查询（校验 → 过滤 → FROM/WHERE）。两套后端必须逐行一致。</summary>
    private static string BuildBase(SqlSession db, string kind, ConsumeReportQuery query, ReportSql ctx)
    {
        ctx.Kind = kind;
        var ps = ctx.Parameters;
        var defaultEnd = kind == "qrcode" && !query.endTime.HasValue ? DateTime.Now : query.endTime;
        var rangeError = ConsumeReportUtil.CheckRange(query.beginTime, defaultEnd, MaxSpanDays, out var bgn, out var end);
        if (rangeError != null) return rangeError;

        var fundMin = query.fundMin ?? query.fundFrom;
        var fundMax = query.fundMax ?? query.fundTo;
        if (fundMin.HasValue || fundMax.HasValue)
        {
            if ((fundMin ?? 0m) < 0 || (fundMax ?? 0m) < 0) return "金额区间两端必须为非负数";
            if (fundMin.HasValue && fundMax.HasValue && fundMin.Value > fundMax.Value) return "金额下限不能大于上限";
        }
        var keyword = ConsumeBiz.Trim(query.keyword);
        if (keyword.Length == 0) keyword = ConsumeBiz.Trim(query.personKeyword);
        if (keyword.Length == 1) return "人员关键字至少输入 2 个字符";

        if (kind == "normal" || kind == "correction" || kind == "manual" || kind == "time" || kind == "qrcode")
        {
            // V4002：不早于结算日 - 12 个月
            if (kind != "qrcode")
            {
                var settle = ConsumeBiz.SettleDate(db);
                if (settle.HasValue && bgn < settle.Value.AddMonths(-12))
                    return "时间范围不得早于结算日前 12 个月，历史数据请走汇总报表";
            }
        }

        ps.Add(SqlSession.P("@bgn", bgn));
        ps.Add(SqlSession.P("@end", end));

        if (kind == "normal" || kind == "correction" || kind == "manual" || kind == "time")
        {
            var timeCol = "c.Consume_Time";
            if (string.Equals(query.timeMode, "download", StringComparison.OrdinalIgnoreCase))
                timeCol = "ISNULL(c.Download_Time, c.Consume_Time)";

            ctx.Select = @"
c.ID_KEY AS idKey, c.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
d.Dept_ID AS deptId, d.Dept_Name AS deptName, p.Card_No AS cardNoRaw,
c.Consume_Time AS consumeTime, c.Consume_Mode AS consumeMode, c.Consume_Fund AS fund,
c.Consume_Copy AS copy, c.Consume_TimeLen AS timeLen, c.Consume_Capacity AS capacity,
c.Card_Balance AS cardBalance, ISNULL(c.Data_Type, 0) AS dataType, c.Download_Time AS downloadTime,
c.MOC_No AS mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(c.MOC_No, '')) AS mocName,
c.Repast_No AS repastNo, ISNULL(r.Repast_Name, ISNULL(NULLIF(c.Repast_No, ''), N'未分类')) AS repastName,
c.Ware_ID AS wareId, w.Ware_Name AS wareName, c.Remark AS remark, c.COM_No AS comNo,
c.BS_Biz_Type AS bizType, c.BS_Op_User AS opUser, c.BS_Batch_No AS batchNo, c.System_No AS systemNo,
ISNULL(m.Unit_Price, 0) AS unitPrice, m.Unit AS unitNo";
            if (kind == "time")
            {
                ctx.Select += @", CASE WHEN ABS(ISNULL(c.Consume_Fund, 0) - ISNULL(m.Unit_Price, 0) * ISNULL(c.Consume_TimeLen, 0)) > 0.01 THEN 1 ELSE 0 END AS priceMismatch";
                ctx.Select += ", CASE WHEN ISNULL(c.Data_Type, 0) = 7 THEN N'未结算' ELSE N'已结算' END AS settleStateName";
            }

            ctx.FromWhere = @"
 FROM dbo.XF_Consume c
 JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID AND ISNULL(p.Is_Del, 0) = 0
 LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 LEFT JOIN dbo.ST_Moc m ON m.MOC_No = c.MOC_No
 LEFT JOIN dbo.SF_Repast r ON r.Repast_No = c.Repast_No
 LEFT JOIN dbo.XF_WareInfo w ON w.Ware_ID = c.Ware_ID
 WHERE " + timeCol + " >= @bgn AND " + timeCol + " <= @end";
            ctx.FromWhere += " AND ISNULL(c.System_No, 'SF') = 'SF'";

            if (kind == "normal") ctx.FromWhere += " AND " + ConsumeDataType.NormalFilter;
            else if (kind == "correction") ctx.FromWhere += " AND " + ConsumeDataType.CorrectionFilter;
            else if (kind == "manual") ctx.FromWhere += " AND " + ConsumeDataType.ManualFilter;
            else if (kind == "time")
            {
                ctx.FromWhere += " AND ISNULL(c.Consume_TimeLen, 0) > 0";
                var state = (query.settleState ?? string.Empty).Trim().ToLowerInvariant();
                if (state == "unsettled") ctx.FromWhere += " AND ISNULL(c.Data_Type, 0) = 7";
                else if (state == "settled") ctx.FromWhere += " AND ISNULL(c.Data_Type, 0) <> 7";
            }
            if (kind == "correction" && query.onlyReversal) ctx.FromWhere += " AND c.BS_Biz_Type = 4";

            var dataTypes = ConsumeReportUtil.ParseInts(query.dataTypes);
            if (kind == "normal" && dataTypes.Count > 0)
                ctx.FromWhere += " AND ISNULL(c.Data_Type, 0) IN (" + ConsumeReportUtil.SqlInInts(dataTypes) + ")";
            if (query.dataType.HasValue && (kind == "normal" || kind == "correction"))
                ctx.FromWhere += " AND ISNULL(c.Data_Type, 0) = " + query.dataType.Value.ToString(CultureInfo.InvariantCulture);

            // 过滤：部门（含下级）、人员关键字、机号、餐别、商品、金额
            if (!string.IsNullOrWhiteSpace(query.deptNo))
            {
                ctx.FromWhere += " AND d.Dept_No LIKE @deptLike";
                ps.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
            }
            var deptIds = ConsumeReportUtil.ParseInts(query.deptIds);
            if (deptIds.Count > 0) ctx.FromWhere += " AND p.Dept_ID IN (" + ConsumeReportUtil.SqlInInts(deptIds) + ")";
            if (keyword.Length > 0)
            {
                ctx.FromWhere += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No = @kwExact)";
                ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
                ps.Add(SqlSession.P("@kwExact", keyword));
            }
            if (query.personId.HasValue) ctx.FromWhere += " AND c.Person_ID = " + query.personId.Value.ToString(CultureInfo.InvariantCulture);
            var mocList = ConsumeReportUtil.ParseList(query.mocNos);
            if (!string.IsNullOrWhiteSpace(query.mocNo)) mocList.Add(ConsumeBiz.Trim(query.mocNo));
            if (mocList.Count > 0)
            {
                ctx.FromWhere += " AND c.MOC_No IN (" + ConsumeReportUtil.SqlInStrings(mocList.Distinct()) + ")";
            }
            var repastList = ConsumeReportUtil.ParseList(query.repastNos);
            if (!string.IsNullOrWhiteSpace(query.repastNo)) repastList.Add(ConsumeBiz.Trim(query.repastNo));
            if (repastList.Count > 0)
            {
                ctx.FromWhere += " AND c.Repast_No IN (" + ConsumeReportUtil.SqlInStrings(repastList.Distinct()) + ")";
            }
            if (query.wareId.HasValue) ctx.FromWhere += " AND c.Ware_ID = " + query.wareId.Value.ToString(CultureInfo.InvariantCulture);
            if (fundMin.HasValue) { ctx.FromWhere += " AND c.Consume_Fund >= @fundMin"; ps.Add(SqlSession.P("@fundMin", fundMin.Value)); }
            if (fundMax.HasValue) { ctx.FromWhere += " AND c.Consume_Fund <= @fundMax"; ps.Add(SqlSession.P("@fundMax", fundMax.Value)); }
            ctx.FundExpr = "ISNULL(c.Consume_Fund, 0)";
            ctx.CopyExpr = "ISNULL(c.Consume_Copy, 0)";
            ctx.TimeLenExpr = "ISNULL(c.Consume_TimeLen, 0)";
            return null;
        }

        if (kind == "cleanup" || kind == "fake")
        {
            var isFake = kind == "fake";
            ctx.Select = isFake
                ? @"
e.ID_KEY AS idKey, e.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
d.Dept_Name AS deptName, p.Card_No AS cardNoRaw, e.Consume_Time AS consumeTime, e.Consume_Mode AS consumeMode,
e.Consume_Fund AS fund, e.Consume_Copy AS copy, e.Consume_TimeLen AS timeLen, e.Consume_Capacity AS capacity,
e.Ware_ID AS wareId, e.MOC_No AS mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(e.MOC_No, '')) AS mocName,
e.Card_Balance AS cardBalance, e.Before_Fund AS beforeFund, e.Matching_Time AS matchingTime, e.COM_No AS comNo,
ISNULL(e.Data_Type, 0) AS dataType, e.Download_Time AS downloadTime, NULL AS remark,
CASE WHEN p.Person_ID IS NULL THEN 1 ELSE 0 END AS ownerless"
                : @"
e.ID_KEY AS idKey, e.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
d.Dept_Name AS deptName, p.Card_No AS cardNoRaw, e.Consume_Time AS consumeTime, e.Consume_Mode AS consumeMode,
e.Consume_Fund AS fund, e.Consume_Copy AS copy, e.Consume_TimeLen AS timeLen, e.Consume_Capacity AS capacity,
e.Ware_ID AS wareId, e.MOC_No AS mocNo, ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(e.MOC_No, '')) AS mocName,
e.Card_Balance AS cardBalance, e.Before_Fund AS beforeFund, NULL AS matchingTime, e.COM_No AS comNo,
ISNULL(e.Data_Type, 0) AS dataType, e.Download_Time AS downloadTime, e.Remark AS remark,
CASE WHEN p.Person_ID IS NULL THEN 1 ELSE 0 END AS ownerless";
            var table = isFake ? "XF_ConsumeFake" : "XF_ConsumeCleanup";
            ctx.FromWhere = @"
 FROM dbo." + table + @" e
 LEFT JOIN dbo.ST_Person p ON p.Person_ID = e.Person_ID
 LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
 LEFT JOIN dbo.ST_Moc m ON m.MOC_No = e.MOC_No
 WHERE e.Consume_Time >= @bgn AND e.Consume_Time <= @end";
            if (!isFake && !query.includesCleaned) ctx.FromWhere += " AND ISNULL(e.Data_Type, 0) <> 81";
            if (!string.IsNullOrWhiteSpace(query.deptNo))
            {
                ctx.FromWhere += " AND d.Dept_No LIKE @deptLike";
                ps.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
            }
            var deptIds = ConsumeReportUtil.ParseInts(query.deptIds);
            if (deptIds.Count > 0) ctx.FromWhere += " AND p.Dept_ID IN (" + ConsumeReportUtil.SqlInInts(deptIds) + ")";
            if (query.dataType.HasValue)
                ctx.FromWhere += " AND ISNULL(e.Data_Type, 0) = " + query.dataType.Value.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(query.mocNo))
            {
                ctx.FromWhere += " AND e.MOC_No = @mocNo";
                ps.Add(SqlSession.P("@mocNo", ConsumeBiz.Trim(query.mocNo)));
            }
            if (keyword.Length > 0)
            {
                ctx.FromWhere += " AND (p.Card_No LIKE @kw OR p.Person_No LIKE @kw OR p.Person_Name LIKE @kw)";
                ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
            }
            if (fundMin.HasValue) { ctx.FromWhere += " AND e.Consume_Fund >= @fundMin"; ps.Add(SqlSession.P("@fundMin", fundMin.Value)); }
            if (fundMax.HasValue) { ctx.FromWhere += " AND e.Consume_Fund <= @fundMax"; ps.Add(SqlSession.P("@fundMax", fundMax.Value)); }
            ctx.FundExpr = "ISNULL(e.Consume_Fund, 0)";
            ctx.CopyExpr = "ISNULL(e.Consume_Copy, 0)";
            ctx.TimeLenExpr = "ISNULL(e.Consume_TimeLen, 0)";
            return null;
        }

        // qrcode
        ctx.Select = @"
q.ID_Key AS idKey, q.Person_id AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
q.Card_No AS cardNoRaw, q.OrderID AS orderId, q.Consume_Fund AS fund, q.Subsidy_Fund AS subsidyFund,
q.Consume_Time AS consumeTime, q.Pay_state AS payState, q.Moc_No AS mocNo,
ISNULL(NULLIF(m.MOC_Name, ''), ISNULL(q.Moc_No, '')) AS mocName,
q.Repast_No AS repastNo, ISNULL(r.Repast_Name, ISNULL(NULLIF(q.Repast_No, ''), N'未分类')) AS repastName,
q.Ware_ID AS wareId, q.pay_type AS payType, q.recv_info AS recvInfo, q.System_No AS systemNo";
        ctx.FromWhere = @"
 FROM dbo.XF_PayRecord q
 LEFT JOIN dbo.ST_Person p ON p.Person_ID = q.Person_id
 LEFT JOIN dbo.ST_Moc m ON m.MOC_No = q.Moc_No
 LEFT JOIN dbo.SF_Repast r ON r.Repast_No = q.Repast_No
 WHERE q.Consume_Time >= @bgn AND q.Consume_Time <= @end";
        if (!string.IsNullOrWhiteSpace(query.deptNo))
        {
            ctx.FromWhere += " AND EXISTS (SELECT 1 FROM dbo.ST_Person pd LEFT JOIN dbo.ST_Department dd ON dd.Dept_ID = pd.Dept_ID WHERE pd.Person_ID = q.Person_id AND dd.Dept_No LIKE @deptLike)";
            ps.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
        }
        var qrDeptIds = ConsumeReportUtil.ParseInts(query.deptIds);
        if (qrDeptIds.Count > 0)
            ctx.FromWhere += " AND EXISTS (SELECT 1 FROM dbo.ST_Person pd WHERE pd.Person_ID = q.Person_id AND pd.Dept_ID IN (" + ConsumeReportUtil.SqlInInts(qrDeptIds) + "))";
        if (query.onlyNotConnected) ctx.FromWhere += " AND q.Pay_state = 0";
        else if (query.onlyFailed) ctx.FromWhere += " AND q.Pay_state IN (2, 3)";
        var payStates = ConsumeReportUtil.ParseInts(query.payState);
        if (payStates.Count > 0) ctx.FromWhere += " AND q.Pay_state IN (" + ConsumeReportUtil.SqlInInts(payStates) + ")";
        var qrMocs = ConsumeReportUtil.ParseList(query.mocNos);
        if (!string.IsNullOrWhiteSpace(query.mocNo)) qrMocs.Add(ConsumeBiz.Trim(query.mocNo));
        if (qrMocs.Count > 0) ctx.FromWhere += " AND q.Moc_No IN (" + ConsumeReportUtil.SqlInStrings(qrMocs.Distinct()) + ")";
        if (keyword.Length > 0)
        {
            ctx.FromWhere += " AND (p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR q.OrderID LIKE @kw OR q.Card_No LIKE @kw)";
            ps.Add(SqlSession.P("@kw", "%" + keyword + "%"));
        }
        if (fundMin.HasValue) { ctx.FromWhere += " AND q.Consume_Fund >= @fundMin"; ps.Add(SqlSession.P("@fundMin", fundMin.Value)); }
        if (fundMax.HasValue) { ctx.FromWhere += " AND q.Consume_Fund <= @fundMax"; ps.Add(SqlSession.P("@fundMax", fundMax.Value)); }
        ctx.FundExpr = "ISNULL(q.Consume_Fund, 0)";
        ctx.CopyExpr = "0";
        ctx.TimeLenExpr = "0";
        return null;
    }

    private static void ApplySort(ReportSql ctx, string sort)
    {
        var key = (sort ?? string.Empty).Trim().ToLowerInvariant();
        if (key == "fund_desc" || key == "funddesc") ctx.Order = "fund DESC, consumeTime DESC, idKey DESC";
        else if (key == "fund_asc" || key == "fundasc") ctx.Order = "fund ASC, consumeTime DESC, idKey DESC";
        else if (key == "time_asc") ctx.Order = "consumeTime ASC, idKey ASC";
        else ctx.Order = "consumeTime DESC, idKey DESC";
    }

    private static void NormalizeRow(string kind, Dictionary<string, object> row, ConsumeReportQuery query)
    {
        var raw = row.TryGetValue("cardNoRaw", out var cardRaw) ? Convert.ToString(cardRaw, CultureInfo.InvariantCulture) : null;
        row.Remove("cardNoRaw");
        row["cardNo"] = ConsumeReportUtil.MaskCardNo(raw);

        if (row.ContainsKey("dataType"))
        {
            var dt = ToInt(row["dataType"]);
            row["dataTypeName"] = ConsumeDataType.Text(dt);
        }
        if (row.ContainsKey("consumeMode"))
            row["modeName"] = ConsumeDataType.ConsumeModeText(ToInt(row["consumeMode"]));

        if (kind == "correction" || kind == "manual")
        {
            var biz = row.TryGetValue("bizType", out var bizRaw) ? bizRaw : null;
            var bizType = biz == null || biz == DBNull.Value ? 0 : ToInt(biz);
            row["bizTypeName"] = BizTypeName(bizType);
        }
        if (kind == "qrcode")
        {
            var state = ToInt(row["payState"]);
            row["payStateName"] = ConsumeDataType.PayStateText(state);
            var recv = row.TryGetValue("recvInfo", out var recvRaw) ? Convert.ToString(recvRaw, CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
            row["recvLength"] = recv.Length;
            if (!query.fullRecv && recv.Length > 200) row["recvInfo"] = recv.Substring(0, 200);
        }
        if (kind == "time" && row.TryGetValue("dataType", out var tdt) && ToInt(tdt) == 7)
            row["settleStateName"] = "未结算";
    }

    private static int ToInt(object value)
    {
        if (value == null || value == DBNull.Value) return 0;
        int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
        return result;
    }

    private static string Row(Dictionary<string, object> row, string key)
    {
        return row.TryGetValue(key, out var value) ? ConsumeReportUtil.Text(value) : string.Empty;
    }

    private static string Money(Dictionary<string, object> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value == null || value == DBNull.Value) return "0.00";
        try { return Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("0.00", CultureInfo.InvariantCulture); }
        catch { return "0.00"; }
    }

    private static void MaskRow(Dictionary<string, object> row)
    {
        var raw = row.TryGetValue("cardNoRaw", out var cardRaw) ? Convert.ToString(cardRaw, CultureInfo.InvariantCulture) : null;
        row.Remove("cardNoRaw");
        row["cardNo"] = ConsumeReportUtil.MaskCardNo(raw);
        if (row.ContainsKey("dataType")) row["dataTypeName"] = ConsumeDataType.Text(ToInt(row["dataType"]));
        if (row.ContainsKey("consumeMode")) row["modeName"] = ConsumeDataType.ConsumeModeText(ToInt(row["consumeMode"]));
    }

    private static string BizTypeName(int bizType)
        {
            switch (bizType)
            {
                case 1: return "纠错冲销";
                case 2: return "补录";
                case 3: return "U盘导入";
                case 4: return "冲正";
                default: return "终端写入";
            }
        }
    }
}

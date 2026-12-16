using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Consume
    {


    /// <summary>
    /// 消费纠错（文档第五章，菜单 900222）。与 CS 的 fnSaveCorrectConsume 行为一致：
    /// 原记录标 Data_Type=3、插一条负数冲销记录、退回余额；差异是整事务提交（CS 失败只写日志）
    /// 并补上小账户还原与留痕（文档 5.7）。
    /// </summary>
    [RoutePrefix("api/consume/correction")]
    public class ConsumeCorrectionController : BsConsumeControllerBase
    {
        private const string Purpose = "correction";

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        /// <summary>GET api/consume/correction/candidates：按人员与时间查可纠错流水（不可纠错的也返回并标注原因）。</summary>
        [HttpGet]
        [Route("candidates")]
        [BsRequire("consume:correction:view")]
        public IHttpActionResult Candidates([FromUri] ConsumeRecordQuery query)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = query.beginTime ?? DateTime.Today;
                var end = query.endTime ?? DateTime.Now;
                if (begin > end) return BsApi.BadRequest("起始时间不能晚于结束时间");

                var keyword = ConsumeBiz.Trim(query.keyword);
                var where = " WHERE c.Consume_Time >= @begin AND c.Consume_Time <= @end2";
                var parameters = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end2", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end),
                };
                if (keyword.Length > 0)
                {
                    where += " AND (p.Person_No LIKE @key OR p.Person_Name LIKE @key";
                    parameters.Add(SqlSession.P("@key", "%" + keyword + "%"));
                    if (keyword.Length >= 4 && keyword.All(char.IsDigit))
                    {
                        where += " OR p.Card_No = @cardNo";
                        parameters.Add(SqlSession.P("@cardNo", keyword));
                    }
                    where += ")";
                }
                if (query.personId.HasValue)
                {
                    where += " AND c.Person_ID = @personId";
                    parameters.Add(SqlSession.P("@personId", query.personId.Value));
                }
                if (!string.IsNullOrWhiteSpace(query.mocNo))
                {
                    where += " AND c.MOC_No = @mocNo";
                    parameters.Add(SqlSession.P("@mocNo", ConsumeBiz.Trim(query.mocNo)));
                }
                // 部门（含下级）：EXISTS 子查询，兼容 COUNT 与列表查询
                if (!string.IsNullOrWhiteSpace(query.deptNo))
                {
                    where += " AND EXISTS (SELECT 1 FROM dbo.ST_Person sp LEFT JOIN dbo.ST_Department sd ON sd.Dept_ID = sp.Dept_ID" +
                             " WHERE sp.Person_ID = c.Person_ID AND sd.Dept_No LIKE @deptLike)";
                    parameters.Add(SqlSession.P("@deptLike", ConsumeBiz.Trim(query.deptNo) + "%"));
                }

                var pageSize = ConsumeBiz.ClampPageSize(query.pageSize);
                var page = ConsumeBiz.ClampPage(query.page);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_Consume c LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var rows = db.Query<ConsumeFlowRow>(
                    "SELECT * FROM (SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.consumeTime DESC, q.idKey DESC) AS __rn FROM (" +
                    ConsumeFlow.SelectSql + where + @") q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (page - 1) * pageSize),
                        SqlSession.P("@take", pageSize),
                    }).ToArray());

                var settleDate = ConsumeBiz.SettleDate(db);
                var items = rows.Select(row => new
                {
                    row,
                    canCorrect = CanCorrect(row, settleDate, out var reason),
                    blockReason = reason,
                }).ToList();

                return BsApi.Ok(new { total, page, pageSize, items, settleDate });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/correction/{idKey}/preview：纠错预览，校验通过时下发 confirmToken。</summary>
        [HttpGet]
        [Route("{idKey:long}/preview")]
        [BsRequire("consume:correction:view")]
        public IHttpActionResult Preview(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                var error = Validate(db, idKey, out var row, out var card, out var refund, out var smallRefund, out var cardText);
                if (error != null) return error;

                var after = card.cardBalance + refund;
                var limit = db.Scalar(@"SELECT TOP 1 ISNULL(Limit_Fund, 99999) FROM dbo.ST_MOC WHERE MOC_No = @moc",
                    SqlSession.P("@moc", row.mocNo ?? string.Empty));
                var limitFund = limit == null ? 99999m : Convert.ToDecimal(limit, CultureInfo.InvariantCulture);
                if (after > limitFund)
                    return BsApi.Fail((HttpStatusCode)409, "40905", $"纠错后余额 {after:0.00} 元将超过该机限额 {limitFund:0.00} 元，不允许纠错");

                return BsApi.Ok(new
                {
                    idKey,
                    personNo = row.personNo,
                    personName = row.personName,
                    cardNo = cardText,
                    consumeTime = row.consumeTime,
                    consumeFund = row.consumeFund,
                    refundFund = refund,
                    smallRefund,
                    cardBalance = card.cardBalance,
                    balanceAfter = after,
                    dbBalance = card.cardBalance,
                    icBalance = card.icBalance,
                    // 物理写卡（IC 卡）：真实卡号仅用于写卡校验（expectCardNo），界面仍显示脱敏卡号 cardNo
                    cardNoFull = card.cardNo,
                    requireCardWrite = ConsumeCardWrite.IsRequired(db, card),
                    isIcCard = ConsumeCardWrite.IsIcCard(db, card),
                    writeBalance = after,
                    reasonTypes = ReasonTypes(),
                    confirmToken = ConsumeConfirmToken.Issue(db, idKey, CurrentUser, Purpose),
                    expireMinutes = 5,
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/correction：提交纠错（文档 5.6 三步同事务）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("consume:correction:create")]
        public IHttpActionResult Submit(ConsumeCorrectionRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var reasonType = request.reasonType ?? 0;
            var reason = ConsumeBiz.Trim(request.reason);
            var reasonName = ConsumeCorrectionReason.Name(reasonType);
            if (reasonName == null) return BsApi.BadRequest("请选择纠错原因类型");
            if (reason.Length < 4) return BsApi.BadRequest("原因说明至少 4 个字，便于事后追溯");

            var db = SqlAccess.Open();
            var traceId = ConsumeBiz.TraceId();
            try
            {
                // 幂等：同一 Trace_ID 的纠错已成功时直接回放（文档 V0508）
                var hit = ConsumeBizLog.FindSuccess(db, traceId, ConsumeBizLog.OpCorrection);
                if (hit != null)
                    return BsApi.Ok(new
                    {
                        reversalId = hit.targetId,
                        traceId,
                        idempotent = true,
                        message = "该请求已处理，返回上次结果",
                    });

                if (!ConsumeConfirmToken.Validate(db, request.confirmToken, request.idKey, CurrentUser, Purpose))
                    return BsApi.BadRequest("预览已过期或未预览，请重新预览后再提交");

                var error = Validate(db, request.idKey, out var row, out var card, out var refund, out var smallRefund, out _);
                if (error != null) return error;

                // V0510：纠错后余额不得超过该机限额（与预览同口径，提交时再判一次）
                var limit = db.Scalar(@"SELECT TOP 1 ISNULL(Limit_Fund, 99999) FROM dbo.ST_MOC WHERE MOC_No = @moc",
                    SqlSession.P("@moc", row.mocNo ?? string.Empty));
                var limitFund = limit == null ? 99999m : Convert.ToDecimal(limit, CultureInfo.InvariantCulture);
                if (card.cardBalance + refund > limitFund)
                    return BsApi.Fail((HttpStatusCode)409, "40905", $"纠错后余额将超过该机限额 {limitFund:0.00} 元，不允许纠错");

                // 文档 V0507：不给自己改自己的账
                if (!string.IsNullOrWhiteSpace(row.opUser) &&
                    string.Equals(row.opUser, CurrentUser, StringComparison.OrdinalIgnoreCase))
                    return BsApi.Fail((HttpStatusCode)403, "40301", "不能纠错自己录入的流水，请由其他出纳或管理员操作");

                // IC 卡资金安全：必须先写物理卡且卡号匹配，才允许记账（与充值/取款同口径）
                string cwCode, cwMsg;
                if (!ConsumeCardWrite.Check(db, card, request.cardWritten, request.writeCardNo, out cwCode, out cwMsg))
                    return BsApi.Fail((HttpStatusCode)422, cwCode, cwMsg);

                db.Begin();
                try
                {
                    // 1. 抢占并标记原记录：受影响行数为 0 说明已被他人处理
                    var marked = db.Exec("UPDATE dbo.XF_Consume SET Data_Type = 3 WHERE ID_Key = @id AND ISNULL(Data_Type, 0) <> 3",
                        SqlSession.P("@id", request.idKey));
                    if (marked != 1)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40901", "该笔流水已被处理，请刷新后重试");
                    }

                    // 2. 事务内锁定卡行：按提交时的当前余额计算冲销后的卡上/库余额
                    var locked = ConsumeCard.Lock(db, row.personId);
                    if (locked == null)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40903", "卡账户不存在，无法退回余额");
                    }
                    // 字段口径：Before_Fund=本条流水消费金额（冲销为负）；Card_Balance=消费后卡上余额（IC 取 IC_Balance+delta，ID 取库余额）；DB_Balance=消费后库余额
                    var dbBalanceAfter = locked.cardBalance + refund;
                    var cardBalanceAfter = ConsumeCardWrite.IsIcCard(db, locked) ? (locked.icBalance ?? 0m) + refund : dbBalanceAfter;
                    var afterSmallBalance = (locked.smallBalance ?? 0m) + smallRefund;
                    if (dbBalanceAfter > limitFund)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40905", $"纠错后余额将超过该机限额 {limitFund:0.00} 元，不允许纠错");
                    }

                    // 3. 插入负数冲销记录
                    db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund,
           Consume_Copy, Consume_TimeLen, Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No,
           Card_Balance, DB_Balance, Card_SmallAccount, Data_Type, Remark,
           BS_Biz_Type, BS_Op_User)
    SELECT Person_ID, System_No, Consume_Mode, GETDATE(), -Consume_Fund, -Consume_Fund,
           -ISNULL(Consume_Copy, 0), -ISNULL(Consume_TimeLen, 0), -ISNULL(Consume_Capacity, 0),
           Repast_No, Ware_ID, MOC_No, NULL,
           @cardBalanceAfter, @dbBalanceAfter, @afterSmallBalance,
           3, N'纠错冲销',
           1, @user
      FROM dbo.XF_Consume WHERE ID_Key = @id",
                        SqlSession.P("@cardBalanceAfter", cardBalanceAfter),
                        SqlSession.P("@dbBalanceAfter", dbBalanceAfter),
                        SqlSession.P("@afterSmallBalance", afterSmallBalance),
                        SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                        SqlSession.P("@id", request.idKey));

                    var reversalId = db.ScalarInt("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");

                    // 4. 退回余额（同一事务内，卡行已加行锁）
                    ConsumeCard.Adjust(db, row.personId, refund, smallRefund);
                    var after = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p", SqlSession.P("@p", row.personId));

                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpCorrection, "XF_Consume", request.idKey,
                        before: new { idKey = request.idKey, dataType = row.dataType, consumeFund = row.consumeFund, cardBalance = card.cardBalance },
                        after: new { newId = reversalId, refundFund = refund, smallRefund, cardBalance = after, reasonType, reasonName, reason },
                        fundDelta: refund, balanceAfter: after == null ? null : (decimal?)Convert.ToDecimal(after, CultureInfo.InvariantCulture),
                        operatorNo: CurrentUser, remark: reasonName);

                    db.Commit();

                    return BsApi.Ok(new
                    {
                        reversalId,
                        refundFund = refund,
                        smallRefund,
                        cardBalance = after,
                        dbBalance = after,
                        traceId,
                        reasonName,
                        message = $"纠错完成，已退回 {refund:0.00} 元",
                    });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpCorrection, "XF_Consume", request.idKey,
                        success: false, errorCode: "50001", errorMsg: ex.Message, operatorNo: CurrentUser, remark: reasonName);
                    return BsApi.ServerError("纠错失败，数据库已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/correction/{idKey}：纠错结果（原记录 + 冲销记录）。</summary>
        [HttpGet]
        [Route("{idKey:long}")]
        [BsRequire("consume:correction:view")]
        public IHttpActionResult Result(long idKey)
        {
            var db = SqlAccess.Open();
            try
            {
                var source = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id", SqlSession.P("@id", idKey));
                if (source == null) return BsApi.NotFound("流水不存在");

                var reversal = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + @"
     WHERE c.BS_Biz_Type = 1 AND c.Person_ID = @person AND c.Consume_Fund = -@fund
     ORDER BY c.ID_KEY DESC", SqlSession.P("@person", source.personId), SqlSession.P("@fund", source.consumeFund));

                var logs = db.Query<ConsumeTraceRow>(@"
    SELECT Log_ID AS logId, Trace_ID AS traceId, Op_Type AS opType, Target_Table AS targetTable, Target_ID AS targetId,
           Before_Json AS beforeJson, After_Json AS afterJson, Fund_Delta AS fundDelta, Balance_After AS balanceAfter,
           Result AS result, Error_Code AS errorCode, Error_Msg AS errorMsg, Operator AS operatorNo, Op_Time AS opTime, Remark AS remark
      FROM dbo.BS_BizOpLog WHERE Target_Table = 'XF_Consume' AND Target_ID = @id ORDER BY Log_ID DESC",
                    SqlSession.P("@id", idKey));

                return BsApi.Ok(new { source, reversal, logs });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/correction/export：导出纠错记录（按留痕表 Op_Type=1）。</summary>
        [HttpPost]
        [Route("export")]
        [BsRequire("consume:correction:export")]
        public IHttpActionResult Export(ConsumeRecordQuery query)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = query.beginTime ?? DateTime.Today;
                var end = query.endTime ?? DateTime.Now;
                if (begin > end) return BsApi.BadRequest("起始时间不能晚于结束时间");
                if ((end.Date - begin.Date).TotalDays > 366) return BsApi.BadRequest("时间跨度不得超过 366 天");

                var rows = db.Query<ConsumeTraceRow>(@"
    SELECT Log_ID AS logId, Trace_ID AS traceId, Op_Type AS opType, Target_Table AS targetTable, Target_ID AS targetId,
           Before_Json AS beforeJson, After_Json AS afterJson, Fund_Delta AS fundDelta, Balance_After AS balanceAfter,
           Result AS result, Error_Code AS errorCode, Error_Msg AS errorMsg, Operator AS operatorNo, Op_Time AS opTime, Remark AS remark
      FROM dbo.BS_BizOpLog
     WHERE Op_Type = @op AND Op_Time >= @begin AND Op_Time <= @end
     ORDER BY Log_ID DESC",
                    SqlSession.P("@op", (byte)ConsumeBizLog.OpCorrection),
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end));

                var csv = new StringBuilder();
                csv.AppendLine("留痕号,时间,操作人,原流水,退回金额,结果,原因,错误码,错误说明");
                foreach (var row in rows)
                {
                    csv.AppendLine(string.Join(",",
                        row.logId.ToString(CultureInfo.InvariantCulture),
                        row.opTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        Csv(row.operatorNo),
                        row.targetId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                        (row.fundDelta ?? 0).ToString("0.00", CultureInfo.InvariantCulture),
                        row.result == 1 ? "成功" : "失败",
                        Csv(row.remark), Csv(row.errorCode), Csv(row.errorMsg)));
                }

                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpExport, "BS_BizOpLog", null,
                    after: new { rows = rows.Count, from = begin, to = end }, operatorNo: CurrentUser, remark: "导出纠错记录");

                var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
                return ResponseMessage(BsConsumeFile.Content(bytes, "text/csv", "消费纠错_" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv"));
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 内部实现 ---------------- */

        private static string Csv(string value)
        {
            var text = (value ?? string.Empty).Replace("\"", "\"\"");
            return text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + text + "\"" : text;
        }

        private static object[] ReasonTypes() => new object[]
        {
            new { value = 1, label = "金额错误" },
            new { value = 2, label = "重复扣款" },
            new { value = 3, label = "终端错刷" },
            new { value = 4, label = "人员错认" },
            new { value = 9, label = "其他" },
        };

        /// <summary>V0501/V0502/V0505/V0509 的统一判定，预览与提交各调一次（文档 11.1 的双重校验）。</summary>
        private IHttpActionResult Validate(SqlSession db, long idKey, out ConsumeFlowRow row, out ConsumeCardRow card,
            out decimal refund, out decimal smallRefund, out string cardNo)
        {
            row = null; card = null; refund = 0m; smallRefund = 0m; cardNo = string.Empty;

            row = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id", SqlSession.P("@id", idKey));
            if (row == null) return BsApi.NotFound("流水不存在，可能已被归档");
            if (row.dataType == 3) return BsApi.Fail((HttpStatusCode)409, "40901", "该笔流水已被处理（软件纠错记录），请刷新后重试");
            if (row.bizType == 4) return BsApi.Fail((HttpStatusCode)409, "40904", "该笔已冲正，不能重复处理");
            if (row.consumeFund <= 0) return BsApi.BadRequest("该笔不是正数消费流水，无法纠错");

            var settleDate = ConsumeBiz.SettleDate(db);
            if (ConsumeBiz.IsSettled(settleDate, row.consumeTime))
                return BsApi.Fail((HttpStatusCode)409, "40902", "该笔已结算，纠错会导致月结不平，请到「异常与冲正」发起冲正");

            card = ConsumeCard.Get(db, row.personId);
            if (card == null) return BsApi.Fail((HttpStatusCode)409, "40903", "该人员没有卡账户，无法退回余额");
            if ((card.cardState ?? 0) != 0) return BsApi.Fail((HttpStatusCode)409, "40903", "卡状态异常（注销/冻结），请先到卡务中心处理");
            cardNo = ConsumeBiz.MaskCardNo(card.cardNo);

            refund = row.consumeFund;
            smallRefund = ConsumeBiz.SmallAccountRefund(row.consumeFund, row.smallAccount);
            return null;
        }

        private static bool CanCorrect(ConsumeFlowRow row, DateTime? settleDate, out string reason)
        {
            reason = row.dataType == 3 ? "已是纠错记录"
                : row.bizType == 4 ? "已冲正"
                : row.consumeFund <= 0 ? "非正数流水"
                : ConsumeBiz.IsSettled(settleDate, row.consumeTime) ? "已结算，请走冲正"
                : null;
            return reason == null;
        }
    }

    public class ConsumeCorrectionRequest
    {
        public long idKey { get; set; }
        public int? reasonType { get; set; }
        public string reason { get; set; }
        public string confirmToken { get; set; }
        /// <summary>IC 卡是否已写物理卡（退款后余额）；requireCardWrite 时必须 true。</summary>
        public bool cardWritten { get; set; }
        /// <summary>写卡时读到的真实卡号，用于防拿错卡（与流水人员卡号比对）。</summary>
        public string writeCardNo { get; set; }
    }

    public static class ConsumeCorrectionReason
    {
        public static string Name(int reasonType)
        {
            switch (reasonType)
            {
                case 1: return "金额错误";
                case 2: return "重复扣款";
                case 3: return "终端错刷";
                case 4: return "人员错认";
                case 9: return "其他";
                default: return null;
            }
        }
    }

}

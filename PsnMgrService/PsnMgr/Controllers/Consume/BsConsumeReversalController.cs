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
    /// 异常与冲正（文档第八章，菜单 900225）。CS 没有这个模块，纯新增。
    /// 两个页签：异常清单（只改 XF_ConsumeExcept 的 Action 与 Remark）、冲正单（申请 → 审批 → 执行）。
    /// 两条底线由服务端强制：任何金额都必须他人审批（V0806）、只有“已通过”才能执行（V0807）。
    /// </summary>
    [RoutePrefix("api/consume/reversal")]
    public class ConsumeReversalController : BsConsumeControllerBase
    {
        /// <summary>Action 取值（文档 8.7 / Q08 暂定）：1 已转冲正、2 已忽略、3 待复核。</summary>
        private const int ActionToReversal = 1;
        private const int ActionIgnored = 2;
        private const int ActionReview = 3;

        private static string CurrentUser { get { return BsIdentity.CurrentUserNo(); } }

        /* ---------------- 异常清单 ---------------- */

        /// <summary>GET api/consume/reversal/exceptions：异常清单，服务端按规则算类型标签（不改库）。</summary>
        [HttpGet]
        [Route("exceptions")]
        [BsRequire("consume:reversal:view")]
        public IHttpActionResult Exceptions(string type = null, DateTime? beginTime = null, DateTime? endTime = null,
            string mocNo = null, string cardNo = null, int? handleStatus = null,
            int page = 1, int pageSize = 50)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = beginTime ?? DateTime.Today.AddDays(-7);
                var end = endTime ?? DateTime.Now;
                if (begin > end) return BsApi.BadRequest("起始时间不能晚于结束时间");

                var where = " WHERE e.Download_Time >= @begin AND e.Download_Time <= @end2";
                var parameters = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end2", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end),
                };
                if (!string.IsNullOrWhiteSpace(mocNo))
                {
                    where += " AND e.MOC_No = @moc";
                    parameters.Add(SqlSession.P("@moc", ConsumeBiz.Trim(mocNo)));
                }
                if (!string.IsNullOrWhiteSpace(cardNo))
                {
                    where += " AND e.Card_no LIKE @card";
                    parameters.Add(SqlSession.P("@card", "%" + ConsumeBiz.Trim(cardNo)));
                }
                if (handleStatus.HasValue)
                {
                    // 0 未处置 / 1 已转冲正 / 2 已忽略 / 3 待复核
                    switch (handleStatus.Value)
                    {
                        case 0:
                            where += " AND e.Action IS NULL";
                            break;
                        case 1:
                            where += " AND e.Action = 1";
                            break;
                        case 2:
                            where += " AND e.Action = 2";
                            break;
                        default:
                            where += " AND e.Action IS NOT NULL";
                            break;
                    }
                }

                var size = ConsumeBiz.ClampPageSize(pageSize);
                var current = ConsumeBiz.ClampPage(page);
                var total = db.ScalarInt("SELECT COUNT(1) FROM dbo.XF_ConsumeExcept e" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var rows = db.Query<ConsumeExceptRow>(@"
    SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY COALESCE(q.downloadTime, GETDATE()) DESC, q.idKey DESC) AS __rn FROM (
    SELECT e.ID_KEY AS idKey, e.Card_no AS cardNo, e.Consume_Mode AS consumeMode, e.Consume_Time AS consumeTimeRaw,
           e.Consume_Fund AS consumeFund, e.Consume_Copy AS consumeCopy, e.Consume_Capacity AS consumeCapacity,
           e.Ware_No AS wareNo, e.MOC_No AS mocNo, e.Card_Balance AS cardBalance, e.Download_Time AS downloadTime,
           e.Action AS action, e.Remark AS remark, e.info1 AS info1, e.info2 AS info2, e.info3 AS info3
      FROM dbo.XF_ConsumeExcept e" + where + @"
    ) q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (current - 1) * size),
                        SqlSession.P("@take", size),
                    }).ToArray());

                var threshold = ConsumeBiz.ParamDecimal(db, "Consume.Except.FundThreshold", 100m);
                var limits = LoadLimits(db);
                var persons = LoadPersons(db, rows.Select(row => ConsumeBiz.Trim(row.cardNo)).Where(no => no.Length > 0).Distinct().ToList());
                var dups = LoadDuplicates(db, rows);

                var items = new List<object>();
                foreach (var row in rows)
                {
                    var tags = new List<object>();
                    if ((row.consumeFund ?? 0m) > threshold || (row.consumeFund ?? 0m) > LimitOf(limits, row.mocNo))
                        tags.Add(new { code = "over", text = "超额", color = "orange" });

                    var time = TryParseTime(row.consumeTimeRaw);
                    if (time == null)
                        tags.Add(new { code = "badtime", text = "时间异常", color = "red" });
                    else if (time.Value > DateTime.Now.AddMinutes(10))
                        tags.Add(new { code = "badtime", text = "时间异常", color = "red" });

                    if (!persons.ContainsKey(ConsumeBiz.Trim(row.cardNo)))
                        tags.Add(new { code = "noperson", text = "无人员", color = "default" });
                    else if (dups.Contains(row.idKey))
                        tags.Add(new { code = "repeat", text = "重复", color = "purple" });

                    if (IsBalanceBroken(row, db))
                        tags.Add(new { code = "balance", text = "余额不平", color = "blue" });

                    if (!string.IsNullOrWhiteSpace(type) && tags.Count > 0)
                    {
                        var match = tags.Any(item => (string)item.GetType().GetProperty("code").GetValue(item) == type);
                        if (!match) continue;
                    }

                    var cardKey = ConsumeBiz.Trim(row.cardNo);
                    ConsumePersonRow person = null;
                    if (cardKey.Length > 0) persons.TryGetValue(cardKey, out person);

                    items.Add(new
                    {
                        row,
                        consumeTime = time,
                        timeText = time?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? row.consumeTimeRaw,
                        timeValid = time != null,
                        personId = person == null ? (int?)null : person.personId,
                        personName = person == null ? null : person.personName,
                        tags,
                        actionText = ActionText(row.action),
                    });
                }

                return BsApi.Ok(new
                {
                    total,
                    page = current,
                    pageSize = size,
                    items,
                    threshold,
                    actions = new object[]
                    {
                        new { value = ActionToReversal, label = "转冲正" },
                        new { value = ActionIgnored, label = "已忽略" },
                        new { value = ActionReview, label = "待复核" },
                    },
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/reversal/exceptions/{idKey}/handle：标记处置（转冲正 / 忽略 / 待复核）。</summary>
        [HttpPost]
        [Route("exceptions/{idKey:long}/handle")]
        [BsRequire("consume:reversal:create")]
        public IHttpActionResult Handle(long idKey, ConsumeExceptHandleRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var action = request.action ?? 0;
            if (!(action == ActionToReversal || action == ActionIgnored || action == ActionReview))
                return BsApi.BadRequest("处置动作只能取 1（转冲正）、2（忽略）、3（待复核）");
            if (action == ActionIgnored && ConsumeBiz.Trim(request.remark).Length == 0)
                return BsApi.BadRequest("标记忽略必须填写原因");

            var db = SqlAccess.Open();
            try
            {
                var row = db.QuerySingleRow("SELECT TOP 1 ID_KEY AS idKey, Action AS action, Remark AS remark FROM dbo.XF_ConsumeExcept WHERE ID_KEY = @id",
                    SqlSession.P("@id", idKey));
                if (row == null) return BsApi.NotFound("异常记录不存在");

                // 只改 Action 与 Remark 两列，其余字段（含原始报文）保持不动（文档 8.2）
                db.Exec("UPDATE dbo.XF_ConsumeExcept SET Action = @action, Remark = @remark WHERE ID_KEY = @id",
                    SqlSession.P("@action", action),
                    SqlSession.P("@remark", ConsumeBiz.Cut(request.remark, 20)),
                    SqlSession.P("@id", idKey));

                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpException, "XF_ConsumeExcept", idKey,
                    before: new { action = row["action"], remark = row["remark"] },
                    after: new { action, actionText = ActionText(action), remark = ConsumeBiz.Cut(request.remark, 20) },
                    operatorNo: CurrentUser, remark: ActionText(action));

                return BsApi.Ok(new { idKey, action, actionText = ActionText(action), message = "处置已记录" });
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 冲正单 ---------------- */

        /// <summary>GET api/consume/reversal/orders：冲正单列表。</summary>
        [HttpGet]
        [Route("orders")]
        [BsRequire("consume:reversal:view")]
        public IHttpActionResult Orders(int? status = null, string keyword = null, DateTime? beginTime = null,
            DateTime? endTime = null, int page = 1, int pageSize = 50)
        {
            var db = SqlAccess.Open();
            try
            {
                var begin = beginTime ?? DateTime.Today.AddDays(-90);
                var end = endTime ?? DateTime.Now;
                var where = " WHERE o.Apply_Time >= @begin AND o.Apply_Time <= @end2";
                var parameters = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@begin", begin),
                    SqlSession.P("@end2", end.TimeOfDay == TimeSpan.Zero ? end.Date.AddDays(1).AddSeconds(-1) : end),
                };
                if (status.HasValue)
                {
                    where += " AND o.Status = @status";
                    parameters.Add(SqlSession.P("@status", status.Value));
                }
                var key = ConsumeBiz.Trim(keyword);
                if (key.Length > 0)
                {
                    where += " AND (o.Reversal_No LIKE @key OR p.Person_No LIKE @key OR p.Person_Name LIKE @key)";
                    parameters.Add(SqlSession.P("@key", "%" + key + "%"));
                }

                var size = ConsumeBiz.ClampPageSize(pageSize);
                var current = ConsumeBiz.ClampPage(page);
                var total = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_ReversalOrder o
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = o.Person_ID" + where, parameters.ToArray());
                // SQL Server 2008 R2 不支持 OFFSET/FETCH，改用 ROW_NUMBER 派生表分页；排序用内层别名（兼容级别 90）
                var items = db.Query<ConsumeReversalRow>(@"
    SELECT * FROM (
    SELECT q.*, ROW_NUMBER() OVER (ORDER BY q.applyTime DESC) AS __rn FROM (
    SELECT o.Reversal_No AS reversalNo, o.Source_Table AS sourceTable, o.Source_ID AS sourceId, o.Person_ID AS personId,
           p.Person_No AS personNo, p.Person_Name AS personName, o.Fund AS fund, o.Reason_Type AS reasonType,
           o.Reason AS reason, o.Status AS status, o.Apply_User AS applyUser, o.Apply_Time AS applyTime,
           o.Approve_User AS approveUser, o.Approve_Time AS approveTime, o.Approve_Remark AS approveRemark,
           o.Execute_Time AS executeTime, o.Exec_ID AS execId, o.Trace_ID AS traceId
      FROM dbo.BS_ReversalOrder o
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = o.Person_ID" + where + @"
    ) q) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take",
                    parameters.Concat(new[]
                    {
                        SqlSession.P("@skip", (current - 1) * size),
                        SqlSession.P("@take", size),
                    }).ToArray());

                foreach (var item in items)
                {
                    item.statusText = StatusText(item.status);
                    item.reasonText = ReasonText(item.reasonType);
                }

                var threshold = ConsumeBiz.ParamDecimal(db, "Consume.Reversal.ApproveThreshold", 500m);
                return BsApi.Ok(new { total, page = current, pageSize = size, items, threshold });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>GET api/consume/reversal/orders/{reversalNo}：冲正单详情与时间轴。</summary>
        [HttpGet]
        [Route("orders/{reversalNo}")]
        [BsRequire("consume:reversal:view")]
        public IHttpActionResult Order(string reversalNo)
        {
            var db = SqlAccess.Open();
            try
            {
                var order = LoadOrder(db, reversalNo);
                if (order == null) return BsApi.NotFound("冲正单不存在");

                var source = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id",
                    SqlSession.P("@id", order.sourceId));
                var logs = db.Query<ConsumeTraceRow>(@"
    SELECT Log_ID AS logId, Trace_ID AS traceId, Op_Type AS opType, Target_Table AS targetTable, Target_ID AS targetId,
           Before_Json AS beforeJson, After_Json AS afterJson, Fund_Delta AS fundDelta, Balance_After AS balanceAfter,
           Result AS result, Error_Code AS errorCode, Error_Msg AS errorMsg, Operator AS operatorNo, Op_Time AS opTime, Remark AS remark
      FROM dbo.BS_BizOpLog
     WHERE (Target_Table = 'BS_ReversalOrder' AND Target_ID = @id)
        OR After_Json LIKE @no
     ORDER BY Log_ID", SqlSession.P("@id", order.reversalNo.GetHashCode()), SqlSession.P("@no", "%" + order.reversalNo + "%"));

                var executable = order.status == 1;
                // IC 卡物理写卡信息（与充值/取款同口径）：真实卡号仅用于写卡校验
                var card = ConsumeCard.Get(db, order.personId);
                var writeBalance = (card != null ? card.cardBalance : 0m) + order.fund;
                return BsApi.Ok(new
                {
                    order,
                    source,
                    logs,
                    executable,
                    cardNoFull = card != null ? card.cardNo : null,
                    requireCardWrite = card != null && ConsumeCardWrite.IsRequired(db, card),
                    isIcCard = card != null && ConsumeCardWrite.IsIcCard(db, card),
                    writeBalance,
                    canApprove = order.status == 0,
                    threshold = ConsumeBiz.ParamDecimal(db, "Consume.Reversal.ApproveThreshold", 500m),
                    timeline = new object[]
                    {
                        new { key = "apply", text = "申请", user = order.applyUser, time = order.applyTime, done = true },
                        new { key = "approve", text = order.approveUser == null ? "审批" : (order.status == 3 ? "已驳回" : "审批"), user = order.approveUser, time = order.approveTime, done = order.status == 1 || order.status == 2 || order.status == 3 },
                        new { key = "execute", text = "执行", user = (string)null, time = order.executeTime, done = order.status == 2 },
                    },
                });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/reversal/orders：发起冲正申请（V0801–V0804）。</summary>
        [HttpPost]
        [Route("orders")]
        [BsRequire("consume:reversal:create")]
        public IHttpActionResult Create(ConsumeReversalRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            if (!(request.sourceId > 0)) return BsApi.BadRequest("请指定来源流水");
            var reasonType = request.reasonType ?? 0;
            if (ConsumeReversalReason.Name(reasonType) == null) return BsApi.BadRequest("请选择冲正原因类型");
            if (ConsumeBiz.Trim(request.reason).Length == 0) return BsApi.BadRequest("请填写冲正原因说明");

            var db = SqlAccess.Open();
            try
            {
                var source = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id",
                    SqlSession.P("@id", request.sourceId.Value));
                if (source == null) return BsApi.NotFound("来源流水不存在");
                if (source.bizType == 4) return BsApi.Fail((HttpStatusCode)409, "40904", "该流水已冲正，不能重复申请");

                var settleDate = ConsumeBiz.SettleDate(db);
                var isSettled = ConsumeBiz.IsSettled(settleDate, source.consumeTime);
                if (source.dataType != 3 && !isSettled)
                    return BsApi.Fail((HttpStatusCode)409, "40908", "该笔尚未结算，请走消费纠错（纠错更快且无需审批）");

                var fund = request.fund ?? source.consumeFund;
                if (fund <= 0) return BsApi.BadRequest("冲正金额必须大于 0");
                if (fund > source.consumeFund) return BsApi.BadRequest($"冲正金额不得超过原流水金额 {source.consumeFund:0.00} 元");

                var inFlight = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_ReversalOrder
     WHERE Source_ID = @src AND Status IN (0, 1, 2)", SqlSession.P("@src", source.idKey));
                if (inFlight > 0) return BsApi.Fail((HttpStatusCode)409, "40901", "该流水已有在途或已执行的冲正单，请勿重复申请");

                var reversalNo = NextReversalNo();
                var traceId = ConsumeBiz.TraceId();

                db.Exec(@"
    INSERT INTO dbo.BS_ReversalOrder (Reversal_No, Source_Table, Source_ID, Person_ID, Fund, Reason_Type, Reason,
                                      Status, Apply_User, Apply_Time, Trace_ID)
    VALUES (@no, 'XF_Consume', @src, @person, @fund, @reasonType, @reason, 0, @user, GETDATE(), @trace)",
                    SqlSession.P("@no", reversalNo),
                    SqlSession.P("@src", source.idKey),
                    SqlSession.P("@person", source.personId),
                    SqlSession.P("@fund", fund),
                    SqlSession.P("@reasonType", reasonType),
                    SqlSession.P("@reason", ConsumeBiz.Cut(request.reason, 200)),
                    SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                    SqlSession.P("@trace", traceId));

                ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpReversal, "BS_ReversalOrder", reversalNo.GetHashCode(),
                    after: new { reversalNo, sourceId = source.idKey, fund, reasonType, reasonText = ReasonText(reasonType) },
                    operatorNo: CurrentUser, remark: "发起冲正申请");

                return BsApi.Ok(new { reversalNo, traceId, status = 0, message = "冲正申请已提交，等待他人审批" });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/reversal/orders/{reversalNo}/decision：审批（通过/驳回）。</summary>
        [HttpPost]
        [Route("orders/{reversalNo}/decision")]
        [BsRequire("consume:reversal:approve")]
        public IHttpActionResult Decision(string reversalNo, ConsumeReversalDecisionRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var db = SqlAccess.Open();
            try
            {
                var order = LoadOrder(db, reversalNo);
                if (order == null) return BsApi.NotFound("冲正单不存在");
                if (order.status != 0) return BsApi.Fail((HttpStatusCode)409, "40909", "只有待审的冲正单可以审批");

                // V0806：任何金额都必须由他人审批
                if (string.Equals(order.applyUser, CurrentUser, StringComparison.OrdinalIgnoreCase))
                    return BsApi.Fail((HttpStatusCode)403, "40302", "不能审批自己发起的冲正单，请由其他人审批");

                var threshold = ConsumeBiz.ParamDecimal(db, "Consume.Reversal.ApproveThreshold", 500m);
                var approved = request.approved == true;
                var remark = ConsumeBiz.Trim(request.approveRemark);
                if (!approved && remark.Length == 0) return BsApi.BadRequest("驳回必须填写原因");
                if (approved && order.fund >= threshold && remark.Length == 0)
                    return BsApi.Fail((HttpStatusCode)403, "40302", $"冲正金额达到预警阈值 {threshold:0.00} 元，审批意见必须填写");

                db.Exec(@"
    UPDATE dbo.BS_ReversalOrder
       SET Status = @status, Approve_User = @user, Approve_Time = GETDATE(), Approve_Remark = @remark
     WHERE Reversal_No = @no AND Status = 0",
                    SqlSession.P("@status", approved ? 1 : 3),
                    SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)),
                    SqlSession.P("@remark", ConsumeBiz.Cut(remark, 200)),
                    SqlSession.P("@no", reversalNo));

                ConsumeBizLog.Write(db, ConsumeBiz.TraceId(), ConsumeBizLog.OpReversal, "BS_ReversalOrder", reversalNo.GetHashCode(),
                    before: new { status = 0 },
                    after: new { status = approved ? 1 : 3, approveUser = CurrentUser, approveRemark = remark },
                    operatorNo: CurrentUser, remark: approved ? "审批通过" : "审批驳回");

                return BsApi.Ok(new { reversalNo, status = approved ? 1 : 3, message = approved ? "已通过，等待执行" : "已驳回" });
            }
            finally
            {
                db.Dispose();
            }
        }

        /// <summary>POST api/consume/reversal/orders/{reversalNo}/execute：执行冲正（文档 8.6 四步同事务）。</summary>
        [HttpPost]
        [Route("orders/{reversalNo}/execute")]
        [BsRequire("consume:reversal:create")]
        public IHttpActionResult Execute(string reversalNo, ConsumeReversalExecuteRequest request)
        {
            var db = SqlAccess.Open();
            var traceId = ConsumeBiz.TraceId();
            try
            {
                var order = LoadOrder(db, reversalNo);
                if (order == null) return BsApi.NotFound("冲正单不存在");
                if (order.status != 1) return BsApi.Fail((HttpStatusCode)409, "40909", "只有“已通过”的冲正单可以执行");

                var source = db.QuerySingle<ConsumeFlowRow>(ConsumeFlow.SelectSql + " WHERE c.ID_KEY = @id",
                    SqlSession.P("@id", order.sourceId));
                if (source == null) return BsApi.NotFound("来源流水不存在，可能已被归档");
                if (source.bizType == 4) return BsApi.Fail((HttpStatusCode)409, "40904", "该流水已冲正");
                if (source.dataType == 3) return BsApi.Fail((HttpStatusCode)409, "40901", "该流水已被纠错，不能再冲正");

                var card = ConsumeCard.Get(db, order.personId);
                if (card == null) return BsApi.Fail((HttpStatusCode)409, "40903", "人员卡账户不存在");
                if ((card.cardState ?? 0) != 0) return BsApi.Fail((HttpStatusCode)409, "40903", "卡状态异常，不能冲正");

                // IC 卡资金安全：必须先写物理卡且卡号匹配，才允许记账（与充值/取款同口径）
                string cwCode2, cwMsg2;
                if (!ConsumeCardWrite.Check(db, card, request != null && request.cardWritten, request != null ? request.writeCardNo : null, out cwCode2, out cwMsg2))
                    return BsApi.Fail((HttpStatusCode)422, cwCode2, cwMsg2);

                db.Begin();
                try
                {
                    // 1. 条件更新抢占：影响行数为 0 说明已被他人执行（文档 11.4）
                    var taken = db.Exec(@"UPDATE dbo.BS_ReversalOrder
       SET Status = 2, Execute_Time = GETDATE()
     WHERE Reversal_No = @no AND Status = 1", SqlSession.P("@no", reversalNo));
                    if (taken != 1)
                    {
                        db.Rollback();
                        return BsApi.Fail((HttpStatusCode)409, "40909", "该冲正单已被他人执行，请刷新");
                    }

                    // 2. 反向流水（Data_Type=3、BS_Biz_Type=4、Trace 指向冲正单）
                    // 字段口径：Before_Fund=本条流水消费金额（冲销为负）；Card_Balance=回退后卡上余额（IC 取 IC_Balance+refund，ID 取库余额）；DB_Balance=回退后库余额
                    var smallRefund = ConsumeBiz.SmallAccountRefund(order.fund, source.smallAccount);
                    var dbBalanceAfter = card.cardBalance + order.fund;
                    var cardBalanceAfter = ConsumeCardWrite.IsIcCard(db, card) ? (card.icBalance ?? 0m) + order.fund : dbBalanceAfter;
                    db.Exec(@"
    INSERT INTO dbo.XF_Consume
          (Person_ID, System_No, Consume_Mode, Consume_Time, Consume_Fund, Before_Fund, Consume_Copy, Consume_TimeLen,
           Consume_Capacity, Repast_No, Ware_ID, MOC_No, COM_No, Card_Balance, DB_Balance, Card_SmallAccount,
           Data_Type, Remark, BS_Biz_Type, BS_Op_User)
    VALUES (@person, @system, @mode, GETDATE(), -@fund, -@fund, 0, 0, 0, @repast, @ware, @moc, NULL,
            @cardBalanceAfter, @dbBalanceAfter, @smallAfter, 3, @remark, 4, @user)",
                        SqlSession.P("@person", order.personId),
                        SqlSession.P("@system", source.systemNo ?? "SF"),
                        SqlSession.P("@mode", source.consumeMode),
                        SqlSession.P("@fund", order.fund),
                        SqlSession.P("@cardBalanceAfter", cardBalanceAfter),
                        SqlSession.P("@dbBalanceAfter", dbBalanceAfter),
                        SqlSession.P("@repast", source.repastNo),
                        SqlSession.P("@ware", source.wareId),
                        SqlSession.P("@moc", source.mocNo),
                        SqlSession.P("@smallAfter", (card.smallBalance ?? 0m) + smallRefund),
                        SqlSession.P("@remark", ConsumeBiz.Cut(reversalNo, 20)),
                        SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser, 20)));

                    var execId = db.ScalarInt("SELECT CAST(SCOPE_IDENTITY() AS BIGINT)");

                    // 3. 调整三个余额
                    ConsumeCard.Adjust(db, order.personId, order.fund, smallRefund);
                    var after = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p",
                        SqlSession.P("@p", order.personId));

                    // 4. 回写 Exec_ID 与留痕
                    db.Exec("UPDATE dbo.BS_ReversalOrder SET Exec_ID = @exec WHERE Reversal_No = @no",
                        SqlSession.P("@exec", execId), SqlSession.P("@no", reversalNo));

                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpReversal, "BS_ReversalOrder", reversalNo.GetHashCode(),
                        before: new { status = 1, sourceId = source.idKey, cardBalance = card.cardBalance },
                        after: new { status = 2, newId = execId, reversalNo, fund = order.fund, smallRefund, cardBalance = after, cardWritten = request != null && request.cardWritten },
                        fundDelta: order.fund,
                        balanceAfter: after == null ? null : (decimal?)Convert.ToDecimal(after, CultureInfo.InvariantCulture),
                        operatorNo: CurrentUser, remark: "执行冲正");

                    db.Commit();

                    return BsApi.Ok(new
                    {
                        reversalNo,
                        status = 2,
                        newId = execId,
                        refundFund = order.fund,
                        smallRefund,
                        cardBalance = after,
                        traceId,
                        message = $"冲正完成，已退回 {order.fund:0.00} 元",
                    });
                }
                catch (Exception ex)
                {
                    db.Rollback();
                    ConsumeBizLog.Write(db, traceId, ConsumeBizLog.OpReversal, "BS_ReversalOrder", reversalNo.GetHashCode(),
                        success: false, errorCode: "50001", errorMsg: ex.Message, operatorNo: CurrentUser, remark: "执行冲正失败");
                    return BsApi.ServerError("冲正失败，数据库已回滚：" + ex.Message);
                }
            }
            finally
            {
                db.Dispose();
            }
        }

        /* ---------------- 内部实现 ---------------- */

        private ConsumeReversalRow LoadOrder(SqlSession db, string reversalNo)
        {
            var order = db.QuerySingle<ConsumeReversalRow>(@"
    SELECT o.Reversal_No AS reversalNo, o.Source_Table AS sourceTable, o.Source_ID AS sourceId, o.Person_ID AS personId,
           p.Person_No AS personNo, p.Person_Name AS personName, o.Fund AS fund, o.Reason_Type AS reasonType,
           o.Reason AS reason, o.Status AS status, o.Apply_User AS applyUser, o.Apply_Time AS applyTime,
           o.Approve_User AS approveUser, o.Approve_Time AS approveTime, o.Approve_Remark AS approveRemark,
           o.Execute_Time AS executeTime, o.Exec_ID AS execId, o.Trace_ID AS traceId
      FROM dbo.BS_ReversalOrder o
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = o.Person_ID
     WHERE o.Reversal_No = @no", SqlSession.P("@no", reversalNo));
            if (order != null)
            {
                order.statusText = StatusText(order.status);
                order.reasonText = ReasonText(order.reasonType);
            }
            return order;
        }

        /// <summary>冲正单号：RV + yyyyMMdd + 4 位序号（文档 8.2）。</summary>
        private static string NextReversalNo()
        {
            var prefix = "RV" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var seq = (DateTime.Now.Ticks % 10000).ToString("0000", CultureInfo.InvariantCulture);
            return prefix + seq;
        }

        private static Dictionary<string, decimal> LoadLimits(SqlSession db)
        {
            var rows = db.Query<ConsumeCodeRow>(
                "SELECT MOC_No AS code, CONVERT(varchar(20), ISNULL(Limit_Fund, 99999)) AS name FROM dbo.ST_MOC");
            var map = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var key = ConsumeBiz.Trim(row.code);
                if (key.Length == 0) continue;
                if (decimal.TryParse(ConsumeBiz.Trim(row.name), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                    map[key] = value;
            }
            return map;
        }

        private static decimal LimitOf(Dictionary<string, decimal> limits, string mocNo)
        {
            var key = ConsumeBiz.Trim(mocNo);
            return limits.TryGetValue(key, out var value) ? value : 99999m;
        }

        private static Dictionary<string, ConsumePersonRow> LoadPersons(SqlSession db, List<string> cardNos)
        {
            var map = new Dictionary<string, ConsumePersonRow>(StringComparer.Ordinal);
            if (cardNos.Count == 0) return map;
            var rows = db.Query<ConsumePersonRow>(@"
    SELECT Card_No AS code, Person_ID AS personId, Person_Name AS personName FROM dbo.ST_Person
     WHERE ISNULL(Is_Del, 0) = 0 AND Card_No IN (" + string.Join(",", cardNos.Select((_, i) => "@c" + i)) + ")",
                cardNos.Select((no, i) => SqlSession.P("@c" + i, no)).ToArray());
            foreach (var row in rows)
            {
                var key = ConsumeBiz.Trim(row.code);
                if (key.Length == 0 || map.ContainsKey(key)) continue;
                map[key] = row;
            }
            return map;
        }

        /// <summary>可疑重复：同人员、同机号、同金额且与其他异常记录相隔 60 秒内。</summary>
        private static HashSet<long> LoadDuplicates(SqlSession db, List<ConsumeExceptRow> rows)
        {
            var hits = new HashSet<long>();
            foreach (var row in rows)
            {
                var card = ConsumeBiz.Trim(row.cardNo);
                if (card.Length == 0) continue;
                var time = TryParseTime(row.consumeTimeRaw);
                if (time == null) continue;
                var count = db.ScalarInt(@"
    SELECT COUNT(1) FROM dbo.XF_ConsumeExcept e
     WHERE e.Card_no = @card AND e.MOC_No = @moc AND ABS(DATEDIFF(second, e.Download_Time, @time)) <= 60
       AND e.ID_KEY <> @id AND ISNULL(e.Consume_Fund, 0) = ISNULL(@fund, 0)",
                    SqlSession.P("@card", card),
                    SqlSession.P("@moc", ConsumeBiz.Trim(row.mocNo)),
                    SqlSession.P("@time", time.Value),
                    SqlSession.P("@id", row.idKey),
                    SqlSession.P("@fund", row.consumeFund));
                if (count > 0) hits.Add(row.idKey);
            }
            return hits;
        }

        /// <summary>余额不平：前一笔余额与本笔余额之差应等于本笔金额。</summary>
        private static bool IsBalanceBroken(ConsumeExceptRow row, SqlSession db)
        {
            if (!row.cardBalance.HasValue) return false;
            var time = TryParseTime(row.consumeTimeRaw);
            if (time == null) return false;
            var previous = db.Scalar(@"SELECT TOP 1 c.Card_Balance FROM dbo.XF_Consume c
      LEFT JOIN dbo.ST_Person p ON p.Person_ID = c.Person_ID
     WHERE p.Card_No = @card AND c.Consume_Time <= @time ORDER BY c.Consume_Time DESC, c.ID_KEY DESC",
                SqlSession.P("@card", ConsumeBiz.Trim(row.cardNo)), SqlSession.P("@time", time.Value));
            if (previous == null) return false;
            var before = Convert.ToDecimal(previous, CultureInfo.InvariantCulture);
            return Math.Abs(before - row.cardBalance.Value - (row.consumeFund ?? 0m)) > 0.01m;
        }

        /// <summary>Consume_Time 是 varchar(30)，脏数据按原文显示并标注异常（文档 2.1）。</summary>
        private static DateTime? TryParseTime(string raw)
        {
            var text = ConsumeBiz.Trim(raw);
            if (text.Length == 0) return null;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)) return value;
            if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out value)) return value;
            return null;
        }

        private static string ActionText(int? action)
        {
            switch (action)
            {
                case 1: return "已转冲正";
                case 2: return "已忽略";
                case 3: return "待复核";
                default: return "未处置";
            }
        }

        private static string StatusText(int status)
        {
            switch (status)
            {
                case 0: return "待审";
                case 1: return "已通过";
                case 2: return "已执行";
                case 3: return "已驳回";
                case 4: return "已撤销";
                default: return "未知";
            }
        }

        private static string ReasonText(int reasonType)
        {
            switch (reasonType)
            {
                case 1: return "金额错误";
                case 2: return "重复扣款";
                case 3: return "终端错刷";
                case 4: return "跨期更正";
                case 9: return "其他";
                default: return "未分类";
            }
        }
    }

    public class ConsumePersonRow
    {
        public string code { get; set; }
        public int personId { get; set; }
        public string personName { get; set; }
    }

    public class ConsumeExceptRow
    {
        public long idKey { get; set; }
        public string cardNo { get; set; }
        public int? consumeMode { get; set; }
        public string consumeTimeRaw { get; set; }
        public decimal? consumeFund { get; set; }
        public int? consumeCopy { get; set; }
        public double? consumeCapacity { get; set; }
        public string wareNo { get; set; }
        public string mocNo { get; set; }
        public decimal? cardBalance { get; set; }
        public DateTime? downloadTime { get; set; }
        public int? action { get; set; }
        public string remark { get; set; }
        public string info1 { get; set; }
        public string info2 { get; set; }
        public string info3 { get; set; }
    }

    public class ConsumeExceptHandleRequest
    {
        public int? action { get; set; }
        public string remark { get; set; }
    }

    public class ConsumeReversalRow
    {
        public string reversalNo { get; set; } = string.Empty;
        public string sourceTable { get; set; }
        public long sourceId { get; set; }
        public int personId { get; set; }
        public string personNo { get; set; }
        public string personName { get; set; }
        public decimal fund { get; set; }
        public int reasonType { get; set; }
        public string reasonText { get; set; }
        public string reason { get; set; }
        public int status { get; set; }
        public string statusText { get; set; }
        public string applyUser { get; set; }
        public DateTime? applyTime { get; set; }
        public string approveUser { get; set; }
        public DateTime? approveTime { get; set; }
        public string approveRemark { get; set; }
        public DateTime? executeTime { get; set; }
        public long? execId { get; set; }
        public string traceId { get; set; }
    }

    public class ConsumeReversalRequest
    {
        public long? sourceId { get; set; }
        public decimal? fund { get; set; }
        public int? reasonType { get; set; }
        public string reason { get; set; }
    }

    /// <summary>执行冲正的可选请求体：IC 卡写卡凭据（兼容旧的空 body 调用）。</summary>
    public class ConsumeReversalExecuteRequest
    {
        public bool cardWritten { get; set; }
        public string writeCardNo { get; set; }
    }

    public class ConsumeReversalDecisionRequest
    {
        public bool? approved { get; set; }
        public string approveRemark { get; set; }
    }

    public static class ConsumeReversalReason
    {
        public static string Name(int reasonType)
        {
            switch (reasonType)
            {
                case 1: return "金额错误";
                case 2: return "重复扣款";
                case 3: return "终端错刷";
                case 4: return "跨期更正";
                case 9: return "其他";
                default: return null;
            }
        }
    }

}

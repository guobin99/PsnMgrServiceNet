using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 充值存款。CS 的既有行为：只查人员与卡状态，不校验帐户密码；IC 卡先写卡后写库。
    /// 流水 ST_SupplyFund.Card_Balance 记「充值前余额」；主账户只增加「充值额减小账户额」，
    /// 小账户转账另写 ST_TransferAccount，且不更新 ST_Card.Card_SmallBalance（与 CS 一致）。
    /// </summary>
    [RoutePrefix("api/card/recharges")]
    public class BsRechargesController : ApiController
    {
        /// <summary>GET api/card/recharges/context：读卡或选人后的上下文数据。</summary>
        [HttpGet]
        [Route("context")]
        [BsRequire("card:recharge:view")]
        public IHttpActionResult Context(int personId = 0, string cardNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                string resolveError;
                var id = ResolvePersonId(db, personId, cardNo, out resolveError);
                if (id <= 0) return BsApi.Fail((HttpStatusCode)422, "42201", resolveError ?? "人员不存在");

                var context = FundBiz.Context(db, id);
                if (context == null) return BsApi.Fail(HttpStatusCode.Conflict, "40922", "该人员尚未开户，无法充值");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理充值");

                var max = FundBiz.MaxAmount(db);
                var requireWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1;
                var isIc = CardBiz.IsIcCardType(context.typeNo) || CardBiz.IsIcCardType(context.infoCardType);

                return BsApi.Ok(new
                {
                    context,
                    limits = new
                    {
                        maxAmount = max,
                        smallAccountMax = context.smallAccountMax ?? 0m,
                        requireCardWritten = requireWritten && isIc,
                        isIcCard = isIc,
                        defaultRemark = CardBiz.Config(db, "Card.Fund.RechargeRemark", "窗口充值"),
                    },
                });
            }
        }

        /// <summary>POST api/card/recharges：充值（单事务：流水、余额、清补贴、可选转账）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:recharge:deposit")]
        public IHttpActionResult Deposit([FromBody] FundRechargeRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            decimal amount;
            var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
            if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);

            var small = 0m;
            if (!string.IsNullOrWhiteSpace(request.SmallAmount))
            {
                var smallError = FundBiz.ParseMoney(request.SmallAmount, true, out small);
                if (smallError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", "转账金额" + smallError);
            }

            decimal? clientBefore = null;
            if (!string.IsNullOrWhiteSpace(request.BeforeBalance))
            {
                decimal parsedBefore;
                var beforeError = FundBiz.ParseMoney(request.BeforeBalance, true, out parsedBefore);
                if (beforeError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", "界面余额" + beforeError);
                clientBefore = parsedBefore;
            }

            decimal? clientCard = null;
            if (!string.IsNullOrWhiteSpace(request.CardBalance))
            {
                decimal parsedCard;
                var cardError = FundBiz.ParseMoney(request.CardBalance, true, out parsedCard);
                if (cardError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", "卡片余额" + cardError);
                clientCard = parsedCard;
            }

            using (var db = SqlAccess.Open())
            {
                // 幂等：同一请求号返回首次结果，不重复记账
                var previous = FundBiz.FindByRequest(db, request.RequestNo);
                if (previous != null && previous.opType == FundOpType.Recharge && previous.personId == request.PersonId)
                {
                    return BsApi.Ok(new
                    {
                        logId = previous.idKey,
                        voucherNo = previous.voucherNo,
                        beforeBalance = previous.beforeBalance,
                        afterBalance = previous.afterBalance,
                        smallTransfer = previous.amount,
                        cardNo = previous.cardNo,
                        opTime = previous.opTime,
                        duplicate = true,
                    }, "重复提交，返回首次充值结果");
                }

                var context = FundBiz.Context(db, request.PersonId);
                if (context == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或尚未开户");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理充值");
                if (context.cardState != CardState.Normal)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态为" + CardState.Text(context.cardState) + "，不能充值");

                var max = FundBiz.MaxAmount(db);
                var maxError = FundBiz.CheckMaxAmount(amount, max);
                if (maxError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40021", maxError);

                var before = context.balance ?? 0m;
                var smallBefore = context.smallBalance ?? 0m;
                var subsidyBefore = context.subsidyFund ?? 0m;
                var smallMax = context.smallAccountMax ?? 0m;

                if (small > 0m)
                {
                    if (small > amount) return BsApi.Fail(HttpStatusCode.BadRequest, "40022", "转账金额不能大于本次充值金额");
                    if (smallMax <= 0m)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40023", "卡务参数未设置小账户上限，不允许转入小账户，请先在账户信息设置中配置");
                    if (smallBefore + small > smallMax)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40023",
                            "超出小账户上限：上限 " + smallMax.ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元，当前占用 " + smallBefore.ToString("0.00", CultureInfo.InvariantCulture) + " 元");
                }

                if (clientBefore != null && Math.Abs(clientBefore.Value - before) > 0.005m)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40923", "余额已变化，请刷新后重试");

                var isIc = CardBiz.IsIcCardType(context.typeNo) || CardBiz.IsIcCardType(context.infoCardType);
                var requireWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1;
                if (isIc && requireWritten && !request.CardWritten)
                    return BsApi.Fail((HttpStatusCode)422, "42207", "写卡未完成，不允许记账，请重新读卡写卡");

                // 卡片口径：IC 卡取卡片实读余额；ID 卡或未读卡回退库内余额。库内 before 仍用于记账与余额校验
                var cardBefore = isIc && clientCard != null ? clientCard.Value : before;

                var net = amount - small;
                var voucher = string.IsNullOrWhiteSpace(request.VoucherNo)
                    ? FundBiz.VoucherNo(db, "RC")
                    : request.VoucherNo.Trim();
                var remark = CardBiz.Cut(string.IsNullOrWhiteSpace(request.Remark)
                    ? CardBiz.Config(db, "Card.Fund.RechargeRemark", "窗口充值")
                    : request.Remark, 50);
                var cardNo = context.cardNo;

                long flowId;
                long logId;
                db.Begin();
                try
                {
                    // 1 充值流水：Card_Balance 记充值前卡片余额（IC 卡为卡片实读值，ID 卡/未读卡回退库内余额，与 CS 一致）
                    var inserted = db.Scalar(@"
INSERT INTO dbo.ST_SupplyFund (Person_ID, Supply_Date, Supply_Fund, User_No, Card_Balance, Data_Type, Remark)
OUTPUT INSERTED.ID_KEY
VALUES (@personId, GETDATE(), @amount, @userNo, @cardBefore, 0, @remark)",
                        SqlSession.P("@personId", request.PersonId),
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                        SqlSession.P("@cardBefore", cardBefore),
                        SqlSession.P("@remark", remark));
                    flowId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                    // 2 主账户增加净额；IC 余额同步为「充值前卡片余额 + 净额」（CS 用绝对值覆盖）
                    // 判断走「事务内回读余额」：ST_Card 上有触发器，SQL Server 禁止带触发器的表用
                    // 不带 INTO 的 OUTPUT，而 ExecuteNonQuery 的返回值会被触发器叠加成 2 或 -1
                    db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance = ISNULL(Card_Balance, 0) + @net,
       IC_Balance   = @cardBefore + @net,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId AND Card_State = 0",
                        SqlSession.P("@net", net),
                        SqlSession.P("@cardBefore", cardBefore),
                        SqlSession.P("@personId", request.PersonId));
                    if (!FundBiz.BalanceApplied(db, request.PersonId, before + net))
                    {
                        var reason = CardState.Diagnose(db, request.PersonId);
                        db.Rollback();
                        return BsApi.Fail(HttpStatusCode.Conflict, "40922", "充值未执行：" + reason);
                    }

                    // 2b 充值优先冲抵挂账：库内已按 net 增加，挂账按本次入库额逐笔核销并单独留痕
                    var arrearsSettled = BalanceArrearsBiz.SettleOnRecharge(db, request.PersonId, amount, voucher, userNo);

                    // 3 按帐户类别规则清补贴：只使用补贴的帐户类别不清
                    var subsidyCleared = false;
                    if (request.ClearSubsidy != false)
                        subsidyCleared = FundBiz.ClearSubsidy(db, request.PersonId) > 0;

                    // 4 勾选转账时写小账户转账流水，Card_Balance 记转账前主账户卡片余额（充值前卡片余额 + 充值额）
                    if (small > 0m)
                    {
                        db.Exec(@"
INSERT INTO dbo.ST_TransferAccount (Person_ID, Transfer_Date, Transfer_Fund, User_No, Card_Balance, Remark)
VALUES (@personId, GETDATE(), @small, @userNo, @cardBefore, @remark)",
                            SqlSession.P("@personId", request.PersonId),
                            SqlSession.P("@small", small),
                            SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                            SqlSession.P("@cardBefore", cardBefore + amount),
                            SqlSession.P("@remark", remark));
                    }

                    // 5 资金动作审计，Ext1 记流水主键便于反查
                    logId = FundBiz.WriteLog(db, new FundLogEntry
                    {
                        PersonId = request.PersonId,
                        CardNo = cardNo,
                        OpType = FundOpType.Recharge,
                        Amount = amount,
                        BeforeBalance = before,
                        AfterBalance = before + net,
                        BeforeSmall = smallBefore,
                        AfterSmall = smallBefore,
                        BeforeSubsidy = subsidyBefore,
                        AfterSubsidy = subsidyCleared ? 0m : subsidyBefore,
                        VoucherNo = voucher,
                        RequestNo = request.RequestNo,
                        Source = FundBiz.SourceWeb,
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = remark,
                        Ext1 = flowId.ToString(CultureInfo.InvariantCulture),
                        Ext2 = small > 0m ? "SMALL:" + small.ToString("0.00", CultureInfo.InvariantCulture) : null,
                    });

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("card-fund", "recharge", "ST_SupplyFund", flowId.ToString(CultureInfo.InvariantCulture),
                    new { beforeBalance = before, subsidy = subsidyBefore },
                    new { amount, small, afterBalance = before + net, voucher, cardWritten = request.CardWritten });

                return BsApi.Ok(new
                {
                    logId,
                    flowId,
                    voucherNo = voucher,
                    cardNo,
                    amount,
                    smallTransfer = small,
                    beforeBalance = before,
                    afterBalance = before + net,
                    cardBeforeBalance = cardBefore,
                    cardAfterBalance = cardBefore + net,
                    smallBalance = smallBefore,
                    subsidyCleared = request.ClearSubsidy != false,
                    opUser = userNo,
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>GET api/card/recharges/records：充值记录查询。</summary>
        [HttpGet]
        [Route("records")]
        [BsRequire("card:recharge:view")]
        public IHttpActionResult Records(
            int? personId = null,
            string keyword = null,
            string dateFrom = null,
            string dateTo = null,
            int page = 1,
            int pageSize = 20)
        {
            page = CardRules.ClampPage(page);
            pageSize = CardRules.ClampPageSize(pageSize, 20);
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                var parameters = new List<SqlParameter>();
                var where = new List<string> { "1 = 1" };
                if (personId != null && personId > 0)
                {
                    where.Add("s.Person_ID = @personId");
                    parameters.Add(SqlSession.P("@personId", personId.Value));
                }
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    where.Add("(p.Person_No LIKE @kw OR p.Person_Name LIKE @kw OR p.Card_No LIKE @kw)");
                    parameters.Add(SqlSession.P("@kw", "%" + keyword.Trim() + "%"));
                }
                var from = CardRules.ParseDate(dateFrom);
                if (from != null)
                {
                    where.Add("s.Supply_Date >= @from");
                    parameters.Add(SqlSession.P("@from", from.Value));
                }
                var to = CardRules.ParseDate(dateTo);
                if (to != null)
                {
                    where.Add("s.Supply_Date < DATEADD(day, 1, @to)");
                    parameters.Add(SqlSession.P("@to", to.Value));
                }

                var filter = string.Join(" AND ", where);
                var total = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_SupplyFund s INNER JOIN dbo.ST_Person p ON p.Person_ID = s.Person_ID WHERE " + filter,
                    parameters.ToArray());

                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));
                // 分页用 ROW_NUMBER 而不是 OFFSET/FETCH：本项目库是 SQL Server 2008 R2，
                // OFFSET…FETCH 是 2012 才引入的语法，在 2008 上直接报「'OFFSET' 附近有语法错误」→ 接口 500
                var items = db.Query<FundRecordRow>(@"
SELECT * FROM (
SELECT s.ID_KEY        AS idKey,
       s.Person_ID     AS personId,
       p.Person_No     AS personNo,
       p.Person_Name   AS personName,
       p.Card_No       AS cardNo,
       s.Supply_Fund   AS amount,
       s.Card_Balance  AS beforeBalance,
       s.Supply_Date   AS opTime,
       s.User_No       AS userNo,
       s.Remark        AS remark,
       fl.Voucher_No   AS voucherNo,
       ROW_NUMBER() OVER (ORDER BY s.Supply_Date DESC, s.ID_KEY DESC) AS __rn
  FROM dbo.ST_SupplyFund s
  INNER JOIN dbo.ST_Person p ON p.Person_ID = s.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'RECHARGE' AND Ext1 = CAST(s.ID_KEY AS VARCHAR(20))) fl
 WHERE " + filter + @"
) t WHERE t.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/recharges/records/{id}：充值记录详情。</summary>
        [HttpGet]
        [Route("records/{id:int}")]
        [BsRequire("card:recharge:view")]
        public IHttpActionResult RecordDetail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<FundRecordRow>(@"
SELECT s.ID_KEY        AS idKey,
       s.Person_ID     AS personId,
       p.Person_No     AS personNo,
       p.Person_Name   AS personName,
       p.Card_No       AS cardNo,
       s.Supply_Fund   AS amount,
       s.Card_Balance  AS beforeBalance,
       s.Supply_Date   AS opTime,
       s.User_No       AS userNo,
       s.Remark        AS remark,
       fl.Voucher_No   AS voucherNo
  FROM dbo.ST_SupplyFund s
  INNER JOIN dbo.ST_Person p ON p.Person_ID = s.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'RECHARGE' AND Ext1 = CAST(s.ID_KEY AS VARCHAR(20))) fl
 WHERE s.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("充值记录不存在");

                var log = db.QuerySingle<FundLogRow>(@"
SELECT ID_KEY AS idKey, Request_No AS requestNo, Voucher_No AS voucherNo, Source AS source,
       Op_User AS opUser, Op_Time AS opTime, Client_IP AS clientIp, Remark AS remark
  FROM dbo.BS_FundLog
 WHERE Op_Type = 'RECHARGE' AND Ext1 = @ext", SqlSession.P("@ext", id.ToString(CultureInfo.InvariantCulture)));

                return BsApi.Ok(new { record = row, fundLog = log });
            }
        }

        /// <summary>卡号反查人员：读卡入口只给卡号时使用。</summary>
        private static int ResolvePersonId(SqlSession db, int personId, string cardNo, out string error)
        {
            error = null;
            if (personId > 0) return personId;
            var no = (cardNo ?? string.Empty).Trim();
            if (no.Length == 0)
            {
                error = "请选择人员或输入卡号";
                return 0;
            }
            var found = db.ScalarInt(
                "SELECT TOP 1 Person_ID FROM dbo.ST_Person WHERE Card_No = @no AND ISNULL(Is_Del, 0) = 0 ORDER BY Person_ID",
                SqlSession.P("@no", no));
            if (found <= 0) error = "卡号未对应在册人员";
            return found;
        }

        private static string ClientIp()
        {
            var context = HttpContext.Current;
            if (context == null || context.Request == null) return string.Empty;
            return context.Request.UserHostAddress ?? string.Empty;
        }
    }

    /// <summary>充值请求体。金额按设计文档使用十进制字符串，Newtonsoft 同时接受 JSON 数字。</summary>
    public class FundRechargeRequest
    {
        public int PersonId { get; set; }
        public string CardNo { get; set; }
        public string Amount { get; set; }
        public string SmallAmount { get; set; }
        public string BeforeBalance { get; set; }
        public string CardBalance { get; set; }
        public bool? ClearSubsidy { get; set; }
        public string VoucherNo { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
        public bool CardWritten { get; set; }
    }
}

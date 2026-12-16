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
    /// 小金额转账：把主账户的一部分划入卡内小账户，仅 IC 卡可用。
    /// 与 CS 的差异只有一处——默认校验小账户上限（参数 Card.Transfer.CheckSmallMax，置 0 即与 CS 一致）。
    /// 转账不更新 ST_Card.Card_SmallBalance，小账户余额由终端消费回传维护，避免双计。
    /// </summary>
    [RoutePrefix("api/card/transfers")]
    public class BsTransfersController : ApiController
    {
        /// <summary>GET api/card/transfers/context：读卡上下文与可转账额。</summary>
        [HttpGet]
        [Route("context")]
        [BsRequire("card:transfer:view")]
        public IHttpActionResult Context(int personId = 0, string cardNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                string error;
                var id = ResolvePersonId(db, personId, cardNo, out error);
                if (id <= 0) return BsApi.Fail((HttpStatusCode)422, "42201", error ?? "人员不存在");

                var context = FundBiz.Context(db, id);
                if (context == null) return BsApi.Fail(HttpStatusCode.Conflict, "40922", "该人员尚未开户，无法转账");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理转账");

                var isIc = CardBiz.IsIcCardType(context.typeNo) || CardBiz.IsIcCardType(context.infoCardType);
                var balance = context.balance ?? 0m;
                var smallBalance = context.smallBalance ?? 0m;
                var smallMax = context.smallAccountMax ?? 0m;

                return BsApi.Ok(new
                {
                    context,
                    limits = new
                    {
                        maxAmount = FundBiz.MaxAmount(db),
                        transferable = balance,
                        smallBalance,
                        smallAccountMax = smallMax,
                        smallAvailable = smallMax > 0m ? Math.Max(0m, smallMax - smallBalance) : 0m,
                        isIcCard = isIc,
                        checkSmallMax = CardBiz.ConfigInt(db, "Card.Transfer.CheckSmallMax", 1) == 1,
                        requireCardWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1,
                        pwdConfigured = context.pwdConfigured == 1,
                        lockUntil = CardBiz.PasswordLockedUntil(db, id),
                        defaultRemark = CardBiz.Config(db, "Card.Fund.TransferRemark", "窗口转账"),
                    },
                });
            }
        }

        /// <summary>POST api/card/transfers：转账（写卡 → 流水 → 扣主账户 → 清补贴）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:transfer:transfer")]
        public IHttpActionResult Transfer([FromBody] FundTransferRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            decimal amount;
            var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
            if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);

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
                var previous = FundBiz.FindByRequest(db, request.RequestNo);
                if (previous != null && previous.opType == FundOpType.Transfer && previous.personId == request.PersonId)
                {
                    return BsApi.Ok(new
                    {
                        logId = previous.idKey,
                        voucherNo = previous.voucherNo,
                        cardNo = previous.cardNo,
                        amount = previous.amount,
                        beforeBalance = previous.beforeBalance,
                        afterBalance = previous.afterBalance,
                        duplicate = true,
                    }, "重复提交，返回首次转账结果");
                }

                var context = FundBiz.Context(db, request.PersonId);
                if (context == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或尚未开户");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理转账");

                var isIc = CardBiz.IsIcCardType(context.typeNo) || CardBiz.IsIcCardType(context.infoCardType);
                if (!isIc) return BsApi.Fail(HttpStatusCode.Conflict, "40925", "该卡不是 IC 卡，不支持小账户转账");
                if (context.cardState != CardState.Normal)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态为" + CardState.Text(context.cardState) + "，不能转账");

                var before = context.balance ?? 0m;
                var smallBefore = context.smallBalance ?? 0m;
                var subsidyBefore = context.subsidyFund ?? 0m;
                var smallMax = context.smallAccountMax ?? 0m;
                // 卡片口径：IC 卡取卡片实读余额；未读卡回退库内余额。库内 before 仍用于记账与余额校验
                var cardBefore = clientCard != null ? clientCard.Value : before;

                if (clientBefore != null && Math.Abs(clientBefore.Value - before) > 0.005m)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40923", "余额已变化，请刷新后重试");

                var maxError = FundBiz.CheckMaxAmount(amount, FundBiz.MaxAmount(db));
                if (maxError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40021", maxError);

                // 转账不扣 Min_Balance，只受主账户余额限制（与 CS 一致）
                if (amount > before)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40921",
                        "超出可转账额：可转 " + before.ToString("0.00", CultureInfo.InvariantCulture) + " 元");
                if (clientCard != null && amount > cardBefore)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40921",
                        "超出可转账额：卡片余额 " + cardBefore.ToString("0.00", CultureInfo.InvariantCulture) + " 元");

                if (CardBiz.ConfigInt(db, "Card.Transfer.CheckSmallMax", 1) == 1)
                {
                    if (smallMax <= 0m)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40023", "卡务参数未设置小账户上限，不允许转账，请先在账户信息设置中配置");
                    if (smallBefore + amount > smallMax)
                        return BsApi.Fail(HttpStatusCode.BadRequest, "40023",
                            "超出小账户上限：上限 " + smallMax.ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元，当前占用 " + smallBefore.ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元，还可转入 " + Math.Max(0m, smallMax - smallBefore).ToString("0.00", CultureInfo.InvariantCulture) + " 元");
                }

                var requireWritten = CardBiz.ConfigInt(db, "Card.Fund.RequireCardWritten", 1) == 1;
                if (requireWritten && !request.CardWritten)
                    return BsApi.Fail((HttpStatusCode)422, "42207", "写卡未完成，不允许记账，请重新读卡写卡");

                var pwd = FundBiz.VerifyPassword(db, request.PersonId, request.Password);
                if (!pwd.Ok) return BsApi.Fail(HttpStatusCode.Forbidden, "40302", pwd.Message ?? "帐户密码错误");

                var voucher = FundBiz.VoucherNo(db, "TR");
                var remark = CardBiz.Cut(string.IsNullOrWhiteSpace(request.Remark)
                    ? CardBiz.Config(db, "Card.Fund.TransferRemark", "窗口转账")
                    : request.Remark, 50);
                var cardNo = context.cardNo;
                var subsidyCleared = false;
                long flowId;
                long logId;

                db.Begin();
                try
                {
                    // 1 转账流水：Card_Balance 记转账前主账户卡片余额（IC 卡为卡片实读值，未读卡回退库内余额）
                    var inserted = db.Scalar(@"
INSERT INTO dbo.ST_TransferAccount (Person_ID, Transfer_Date, Transfer_Fund, User_No, Card_Balance, Remark)
OUTPUT INSERTED.ID_KEY
VALUES (@personId, GETDATE(), @amount, @userNo, @cardBefore, @remark)",
                        SqlSession.P("@personId", request.PersonId),
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                        SqlSession.P("@cardBefore", cardBefore),
                        SqlSession.P("@remark", remark));
                    flowId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                    // 2 扣减主账户与 IC 余额，条件含状态与余额下限
                    // 用「事务内回读余额」判断更新是否生效：ST_Card 上有触发器，
                    // SQL Server 禁止带触发器的表用不带 INTO 的 OUTPUT，ExecuteNonQuery 的返回值也会被触发器叠加
                    db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance = ISNULL(Card_Balance, 0) - @amount,
       IC_Balance   = @cardBefore - @amount,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId AND Card_State = 0
   AND ISNULL(Card_Balance, 0) >= @amount",
                        SqlSession.P("@amount", amount),
                        SqlSession.P("@cardBefore", cardBefore),
                        SqlSession.P("@personId", request.PersonId));
                    if (!FundBiz.BalanceApplied(db, request.PersonId, before - amount))
                    {
                        var reason = CardState.Diagnose(db, request.PersonId);
                        db.Rollback();
                        if (!reason.StartsWith("卡状态为正常", StringComparison.Ordinal))
                            return BsApi.Fail(HttpStatusCode.Conflict, "40922", "转账未执行：" + reason);
                        return BsApi.Fail(HttpStatusCode.Conflict, "40921", "转账未执行：余额不足或已被其他窗口取款，请刷新后重试（" + reason + "）");
                    }

                    // 3 按帐户类别规则清补贴
                    subsidyCleared = FundBiz.ClearSubsidy(db, request.PersonId) > 0;

                    logId = FundBiz.WriteLog(db, new FundLogEntry
                    {
                        PersonId = request.PersonId,
                        CardNo = cardNo,
                        OpType = FundOpType.Transfer,
                        Amount = amount,
                        BeforeBalance = before,
                        AfterBalance = before - amount,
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
                    });

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("card-fund", "transfer", "ST_TransferAccount", flowId.ToString(CultureInfo.InvariantCulture),
                    new { beforeBalance = before, smallBalance = smallBefore },
                    new { amount, afterBalance = before - amount, voucher });

                return BsApi.Ok(new
                {
                    logId,
                    flowId,
                    voucherNo = voucher,
                    cardNo,
                    amount,
                    beforeBalance = before,
                    afterBalance = before - amount,
                    cardBeforeBalance = cardBefore,
                    cardAfterBalance = cardBefore - amount,
                    smallBalance = smallBefore,
                    smallBalanceAfter = smallBefore + amount,
                    subsidyCleared,
                    opUser = userNo,
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>GET api/card/transfers/records：转账记录查询。</summary>
        [HttpGet]
        [Route("records")]
        [BsRequire("card:transfer:view")]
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
                    where.Add("t.Person_ID = @personId");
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
                    where.Add("t.Transfer_Date >= @from");
                    parameters.Add(SqlSession.P("@from", from.Value));
                }
                var to = CardRules.ParseDate(dateTo);
                if (to != null)
                {
                    where.Add("t.Transfer_Date < DATEADD(day, 1, @to)");
                    parameters.Add(SqlSession.P("@to", to.Value));
                }

                var filter = string.Join(" AND ", where);
                var total = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_TransferAccount t INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID WHERE " + filter,
                    parameters.ToArray());

                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));
                // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
                var items = db.Query<FundRecordRow>(@"
SELECT * FROM (
SELECT t.ID_KEY          AS idKey,
       t.Person_ID       AS personId,
       p.Person_No       AS personNo,
       p.Person_Name     AS personName,
       p.Card_No         AS cardNo,
       t.Transfer_Fund   AS amount,
       t.Card_Balance    AS beforeBalance,
       t.Transfer_Date   AS opTime,
       t.User_No         AS userNo,
       t.Remark          AS remark,
       fl.Voucher_No     AS voucherNo,
       ROW_NUMBER() OVER (ORDER BY t.Transfer_Date DESC, t.ID_KEY DESC) AS __rn
  FROM dbo.ST_TransferAccount t
  INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'TRANSFER' AND Ext1 = CAST(t.ID_KEY AS VARCHAR(20))) fl
 WHERE " + filter + @"
) x WHERE x.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/transfers/records/{id}：转账详情。</summary>
        [HttpGet]
        [Route("records/{id:int}")]
        [BsRequire("card:transfer:view")]
        public IHttpActionResult RecordDetail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<FundRecordRow>(@"
SELECT t.ID_KEY          AS idKey,
       t.Person_ID       AS personId,
       p.Person_No       AS personNo,
       p.Person_Name     AS personName,
       p.Card_No         AS cardNo,
       t.Transfer_Fund   AS amount,
       t.Card_Balance    AS beforeBalance,
       t.Transfer_Date   AS opTime,
       t.User_No         AS userNo,
       t.Remark          AS remark,
       fl.Voucher_No     AS voucherNo
  FROM dbo.ST_TransferAccount t
  INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'TRANSFER' AND Ext1 = CAST(t.ID_KEY AS VARCHAR(20))) fl
 WHERE t.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("转账记录不存在");

                var log = db.QuerySingle<FundLogRow>(@"
SELECT ID_KEY AS idKey, Request_No AS requestNo, Voucher_No AS voucherNo, Source AS source,
       Op_User AS opUser, Op_Time AS opTime, Client_IP AS clientIp, Remark AS remark
  FROM dbo.BS_FundLog
 WHERE Op_Type = 'TRANSFER' AND Ext1 = @ext", SqlSession.P("@ext", id.ToString(CultureInfo.InvariantCulture)));

                return BsApi.Ok(new { record = row, fundLog = log });
            }
        }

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

    /// <summary>转账请求体。</summary>
    public class FundTransferRequest
    {
        public int PersonId { get; set; }
        public string CardNo { get; set; }
        public string Amount { get; set; }
        public string BeforeBalance { get; set; }
        public string CardBalance { get; set; }
        public string Password { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
        public bool CardWritten { get; set; }
    }
}

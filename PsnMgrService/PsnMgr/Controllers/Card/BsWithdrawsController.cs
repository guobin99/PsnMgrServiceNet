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
    /// 用户取款。必须校验帐户密码，可取款额 = 主账户余额 - 帐户类别最低余额（ST_CardType.Min_Balance）。
    /// 「取全部」受参数控制，语义为清空主账户与补贴，流水备注固定 Clear To 0。
    /// 余额扣减一律使用带条件的 UPDATE（状态 + 余额下限），禁止先查后改，防并发超取。
    /// </summary>
    [RoutePrefix("api/card/withdraws")]
    public class BsWithdrawsController : ApiController
    {
        /// <summary>GET api/card/withdraws/context：读卡上下文与可取款额。</summary>
        [HttpGet]
        [Route("context")]
        [BsRequire("card:withdraw:view")]
        public IHttpActionResult Context(int personId = 0, string cardNo = null)
        {
            using (var db = SqlAccess.Open())
            {
                string error;
                var id = ResolvePersonId(db, personId, cardNo, out error);
                if (id <= 0) return BsApi.Fail((HttpStatusCode)422, "42201", error ?? "人员不存在");

                var context = FundBiz.Context(db, id);
                if (context == null) return BsApi.Fail(HttpStatusCode.Conflict, "40922", "该人员尚未开户，无法取款");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理取款");

                var balance = context.balance ?? 0m;
                var minBalance = context.minBalance ?? 0m;
                var withdrawable = balance - minBalance;
                if (withdrawable < 0m) withdrawable = 0m;

                return BsApi.Ok(new
                {
                    context,
                    limits = new
                    {
                        maxAmount = FundBiz.MaxAmount(db),
                        withdrawable,
                        minBalance,
                        showTakeAll = ShowTakeAll(db),
                        subsidyWillClear = (context.isOnlySubsidy ?? 0) == 0,
                        pwdConfigured = context.pwdConfigured == 1,
                        lockUntil = CardBiz.PasswordLockedUntil(db, id),
                        defaultRemark = CardBiz.Config(db, "Card.Fund.WithdrawRemark", "窗口取款"),
                    },
                });
            }
        }

        /// <summary>POST api/card/withdraws/verify-password：帐户密码校验，只返回结果不写流水。</summary>
        [HttpPost]
        [Route("verify-password")]
        [BsRequire("card:withdraw:view")]
        public IHttpActionResult VerifyPassword([FromBody] FundPasswordRequest request)
        {
            if (request == null || request.PersonId <= 0) return BsApi.BadRequest("请选择人员");
            using (var db = SqlAccess.Open())
            {
                var context = FundBiz.Context(db, request.PersonId);
                if (context == null) return BsApi.Fail(HttpStatusCode.Conflict, "40922", "该人员尚未开户");

                var check = FundBiz.VerifyPassword(db, request.PersonId, request.Password);
                if (!check.Ok)
                {
                    BsAudit.Log("card-fund", "withdraw-password", "ST_Card",
                        request.PersonId.ToString(CultureInfo.InvariantCulture), null, null, false, check.Message);
                    return BsApi.Fail(HttpStatusCode.Forbidden, "40302", check.Message ?? "帐户密码错误");
                }
                return BsApi.Ok(new { ok = true, remaining = check.Remaining });
            }
        }

        /// <summary>POST api/card/withdraws：取款，或取全部（清空主账户与补贴）。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("card:withdraw:withdraw")]
        public IHttpActionResult Withdraw([FromBody] FundWithdrawRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var userNo = BsIdentity.CurrentUserNo() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized("未登录或令牌已过期");

            var takeAll = request.TakeAll;
            var amount = 0m;
            if (!takeAll)
            {
                var amountError = FundBiz.ParseMoney(request.Amount, false, out amount);
                if (amountError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40020", amountError);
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
                var previous = FundBiz.FindByRequest(db, request.RequestNo);
                if (previous != null && previous.opType == FundOpType.Withdraw && previous.personId == request.PersonId)
                {
                    return BsApi.Ok(new
                    {
                        logId = previous.idKey,
                        voucherNo = previous.voucherNo,
                        cardNo = previous.cardNo,
                        amount = previous.amount,
                        beforeBalance = previous.beforeBalance,
                        afterBalance = previous.afterBalance,
                        takeAll,
                        duplicate = true,
                    }, "重复提交，返回首次取款结果");
                }

                var context = FundBiz.Context(db, request.PersonId);
                if (context == null) return BsApi.Fail((HttpStatusCode)422, "42201", "人员不存在或尚未开户");
                if (context.personIsDel == true) return BsApi.Fail((HttpStatusCode)422, "42201", "人员已注销，不能办理取款");
                if (context.cardState != CardState.Normal)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态为" + CardState.Text(context.cardState) + "，不能取款");
                var negativeReason = BalanceArrearsBiz.GuardNegative(db, request.PersonId);
                if (negativeReason != null) return BsApi.Fail(HttpStatusCode.Conflict, "40924", negativeReason);

                var before = context.balance ?? 0m;
                var minBalance = context.minBalance ?? 0m;
                var subsidyBefore = context.subsidyFund ?? 0m;
                var isIc = CardBiz.IsIcCardType(context.typeNo) || CardBiz.IsIcCardType(context.infoCardType);
                // 卡片口径：IC 卡取卡片实读余额；ID 卡或未读卡回退库内余额。库内 before 仍用于记账与余额校验
                var cardBefore = isIc && clientCard != null ? clientCard.Value : before;

                if (clientBefore != null && Math.Abs(clientBefore.Value - before) > 0.005m)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40923", "余额已变化，请刷新后重试");

                if (takeAll)
                {
                    if (ShowTakeAll(db) != 1)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40928", "系统未开启「取全部」，请按普通取款办理");
                    if (before <= 0m) return BsApi.Fail(HttpStatusCode.Conflict, "40921", "主账户余额为 0，无需取全部");
                }
                else
                {
                    var maxError = FundBiz.CheckMaxAmount(amount, FundBiz.MaxAmount(db));
                    if (maxError != null) return BsApi.Fail(HttpStatusCode.BadRequest, "40021", maxError);
                    var withdrawable = before - minBalance;
                    if (amount > withdrawable)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40921",
                            "超出可取款额：可取 " + (withdrawable < 0m ? 0m : withdrawable).ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元（主账户 " + before.ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元，保底 " + minBalance.ToString("0.00", CultureInfo.InvariantCulture) + " 元）");
                    if (isIc && clientCard != null && amount > cardBefore - minBalance)
                        return BsApi.Fail(HttpStatusCode.Conflict, "40921",
                            "超出可取款额：卡片余额 " + cardBefore.ToString("0.00", CultureInfo.InvariantCulture)
                            + " 元，保底 " + minBalance.ToString("0.00", CultureInfo.InvariantCulture) + " 元");
                }

                // 帐户密码必须校验，密码只用于比较，不落库
                var pwd = FundBiz.VerifyPassword(db, request.PersonId, request.Password);
                if (!pwd.Ok) return BsApi.Fail(HttpStatusCode.Forbidden, "40302", pwd.Message ?? "帐户密码错误");

                var voucher = FundBiz.VoucherNo(db, "WD");
                var remark = takeAll
                    ? "Clear To 0"
                    : CardBiz.Cut(string.IsNullOrWhiteSpace(request.Remark)
                        ? CardBiz.Config(db, "Card.Fund.WithdrawRemark", "窗口取款")
                        : request.Remark, 50);
                var cardNo = context.cardNo;
                var subsidyCleared = false;
                long flowId;
                long logId;
                decimal actual;

                db.Begin();
                try
                {
                    if (takeAll)
                    {
                        actual = before;

                        // 取全部：流水金额取清零前余额，备注固定 Clear To 0（CS 无按人过滤，BS 按人员执行）
                        var inserted = db.Scalar(@"
INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, User_No, Card_Balance, Remark)
OUTPUT INSERTED.ID_KEY
SELECT Person_ID, GETDATE(), ISNULL(Card_Balance, 0), @userNo, @cardBefore, @remark
  FROM dbo.ST_Card WHERE Person_ID = @personId AND Card_State = 0",
                            SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                            SqlSession.P("@cardBefore", cardBefore),
                            SqlSession.P("@remark", remark),
                            SqlSession.P("@personId", request.PersonId));
                        if (inserted == null)
                        {
                            db.Rollback();
                            return BsApi.Fail(HttpStatusCode.Conflict, "40922", "卡状态已变化，取全部未执行");
                        }
                        flowId = Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                        // 判断是否真的清零，用「事务内回读余额」而不是 OUTPUT / 受影响行数（ST_Card 上有触发器，两种方式都不可靠）
                        db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance = 0, Subsidy_Fund = 0, IC_Balance = 0, Update_Time = GETDATE()
 WHERE Person_ID = @personId AND Card_State = 0",
                            SqlSession.P("@personId", request.PersonId));
                        if (!FundBiz.BalanceApplied(db, request.PersonId, 0m))
                        {
                            var reason = CardState.Diagnose(db, request.PersonId);
                            db.Rollback();
                            return BsApi.Fail(HttpStatusCode.Conflict, "40922", "取全部未执行：" + reason);
                        }
                        subsidyCleared = true;
                    }
                    else
                    {
                        actual = amount;

                        var inserted = db.Scalar(@"
INSERT INTO dbo.ST_TakeFund (Person_ID, Take_Date, Take_Fund, User_No, Card_Balance, Remark)
OUTPUT INSERTED.ID_KEY
VALUES (@personId, GETDATE(), @amount, @userNo, @cardBefore, @remark)",
                            SqlSession.P("@personId", request.PersonId),
                            SqlSession.P("@amount", amount),
                            SqlSession.P("@userNo", CardBiz.Cut(userNo, 20) ?? string.Empty),
                            SqlSession.P("@cardBefore", cardBefore),
                            SqlSession.P("@remark", remark));
                        flowId = inserted == null ? 0 : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);

                        // 条件带余额下限，由数据库判定是否超取；命中 0 行时按实际状态返回 40922 或 40921。
                        // 判断走「事务内回读余额」：ST_Card 上有触发器，OUTPUT 与受影响行数都不可靠
                        db.Exec(@"
UPDATE dbo.ST_Card
   SET Card_Balance = ISNULL(Card_Balance, 0) - @amount,
       IC_Balance   = @cardBefore - @amount,
       Update_Time  = GETDATE()
 WHERE Person_ID = @personId AND Card_State = 0
   AND ISNULL(Card_Balance, 0) - @amount >= @minBalance",
                            SqlSession.P("@amount", amount),
                            SqlSession.P("@cardBefore", cardBefore),
                            SqlSession.P("@personId", request.PersonId),
                            SqlSession.P("@minBalance", minBalance));
                        if (!FundBiz.BalanceApplied(db, request.PersonId, before - amount))
                        {
                            var reason = CardState.Diagnose(db, request.PersonId);
                            db.Rollback();
                            return BsApi.Fail(HttpStatusCode.Conflict, "40922",
                                "取款未执行：" + reason + "（若卡状态正常，则是余额不足或被其他窗口取款，请刷新后重试）");
                        }

                        subsidyCleared = FundBiz.ClearSubsidy(db, request.PersonId) > 0;
                    }

                    logId = FundBiz.WriteLog(db, new FundLogEntry
                    {
                        PersonId = request.PersonId,
                        CardNo = cardNo,
                        OpType = FundOpType.Withdraw,
                        Amount = actual,
                        BeforeBalance = before,
                        AfterBalance = takeAll ? 0m : before - actual,
                        BeforeSmall = context.smallBalance ?? 0m,
                        AfterSmall = context.smallBalance ?? 0m,
                        BeforeSubsidy = subsidyBefore,
                        AfterSubsidy = subsidyCleared ? 0m : subsidyBefore,
                        VoucherNo = voucher,
                        RequestNo = request.RequestNo,
                        Source = FundBiz.SourceWeb,
                        OpUser = userNo,
                        ClientIp = ClientIp(),
                        Remark = remark,
                        Ext1 = flowId.ToString(CultureInfo.InvariantCulture),
                        Ext2 = takeAll ? "TAKE_ALL" : null,
                    });

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                BsAudit.Log("card-fund", takeAll ? "withdraw-all" : "withdraw", "ST_TakeFund",
                    flowId.ToString(CultureInfo.InvariantCulture),
                    new { beforeBalance = before, subsidy = subsidyBefore },
                    new { amount = actual, afterBalance = takeAll ? 0m : before - actual, voucher });

                return BsApi.Ok(new
                {
                    logId,
                    flowId,
                    voucherNo = voucher,
                    cardNo,
                    amount = actual,
                    beforeBalance = before,
                    afterBalance = takeAll ? 0m : before - actual,
                    cardBeforeBalance = cardBefore,
                    cardAfterBalance = takeAll ? 0m : cardBefore - actual,
                    takeAll,
                    subsidyCleared,
                    opUser = userNo,
                    opTime = DateTime.Now,
                });
            }
        }

        /// <summary>GET api/card/withdraws/records：取款记录查询。</summary>
        [HttpGet]
        [Route("records")]
        [BsRequire("card:withdraw:view")]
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
                    where.Add("t.Take_Date >= @from");
                    parameters.Add(SqlSession.P("@from", from.Value));
                }
                var to = CardRules.ParseDate(dateTo);
                if (to != null)
                {
                    where.Add("t.Take_Date < DATEADD(day, 1, @to)");
                    parameters.Add(SqlSession.P("@to", to.Value));
                }

                var filter = string.Join(" AND ", where);
                var total = db.ScalarInt(
                    "SELECT COUNT(1) FROM dbo.ST_TakeFund t INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID WHERE " + filter,
                    parameters.ToArray());

                parameters.Add(SqlSession.P("@offset", (page - 1) * pageSize));
                parameters.Add(SqlSession.P("@size", pageSize));
                // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
                var items = db.Query<FundRecordRow>(@"
SELECT * FROM (
SELECT t.ID_KEY        AS idKey,
       t.Person_ID     AS personId,
       p.Person_No     AS personNo,
       p.Person_Name   AS personName,
       p.Card_No       AS cardNo,
       t.Take_Fund     AS amount,
       t.Card_Balance  AS beforeBalance,
       t.Take_Date     AS opTime,
       t.User_No       AS userNo,
       t.Remark        AS remark,
       fl.Voucher_No   AS voucherNo,
       ROW_NUMBER() OVER (ORDER BY t.Take_Date DESC, t.ID_KEY DESC) AS __rn
  FROM dbo.ST_TakeFund t
  INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'WITHDRAW' AND Ext1 = CAST(t.ID_KEY AS VARCHAR(20))) fl
 WHERE " + filter + @"
) x WHERE x.__rn BETWEEN @offset + 1 AND @offset + @size", parameters.ToArray());

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/card/withdraws/records/{id}：取款详情。</summary>
        [HttpGet]
        [Route("records/{id:int}")]
        [BsRequire("card:withdraw:view")]
        public IHttpActionResult RecordDetail(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<FundRecordRow>(@"
SELECT t.ID_KEY        AS idKey,
       t.Person_ID     AS personId,
       p.Person_No     AS personNo,
       p.Person_Name   AS personName,
       p.Card_No       AS cardNo,
       t.Take_Fund     AS amount,
       t.Card_Balance  AS beforeBalance,
       t.Take_Date     AS opTime,
       t.User_No       AS userNo,
       t.Remark        AS remark,
       fl.Voucher_No   AS voucherNo
  FROM dbo.ST_TakeFund t
  INNER JOIN dbo.ST_Person p ON p.Person_ID = t.Person_ID
  OUTER APPLY (SELECT TOP 1 Voucher_No FROM dbo.BS_FundLog
                WHERE Op_Type = 'WITHDRAW' AND Ext1 = CAST(t.ID_KEY AS VARCHAR(20))) fl
 WHERE t.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("取款记录不存在");

                var log = db.QuerySingle<FundLogRow>(@"
SELECT ID_KEY AS idKey, Request_No AS requestNo, Voucher_No AS voucherNo, Source AS source,
       Op_User AS opUser, Op_Time AS opTime, Client_IP AS clientIp, Remark AS remark
  FROM dbo.BS_FundLog
 WHERE Op_Type = 'WITHDRAW' AND Ext1 = @ext", SqlSession.P("@ext", id.ToString(CultureInfo.InvariantCulture)));

                return BsApi.Ok(new { record = row, fundLog = log });
            }
        }

        /// <summary>「取全部」开关：优先 CS 参数 IsShowTakeAll，其次 BS 配置 Card.Fund.ShowTakeAll。</summary>
        private static int ShowTakeAll(SqlSession db)
        {
            try
            {
                var value = db.Scalar("SELECT TOP 1 Param_Value FROM dbo.ST_SysParam WHERE Param_Code = 'IsShowTakeAll'") as string;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var text = value.Trim();
                    if (text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return 1;
                    if (text == "0" || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return 0;
                }
            }
            catch
            {
                // ST_SysParam 缺失时回退 BS 配置
            }
            return CardBiz.ConfigInt(db, "Card.Fund.ShowTakeAll", 0);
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

    /// <summary>取款请求体。取全部时 Amount 可不填，服务端按当前余额清零。</summary>
    public class FundWithdrawRequest
    {
        public int PersonId { get; set; }
        public string CardNo { get; set; }
        public string Amount { get; set; }
        public string BeforeBalance { get; set; }
        public string CardBalance { get; set; }
        public string Password { get; set; }
        public bool TakeAll { get; set; }
        public string Remark { get; set; }
        public string RequestNo { get; set; }
        public bool CardWritten { get; set; }
    }

    /// <summary>帐户密码校验请求体。</summary>
    public class FundPasswordRequest
    {
        public int PersonId { get; set; }
        public string Password { get; set; }
    }
}

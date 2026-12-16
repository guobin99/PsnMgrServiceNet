using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 余额校准（菜单 910307）。库内 Card_Balance 为唯一理论基准，支持以库为准/以卡为准；
    /// 校准须双人复核；Admin（账号 Admin 或角色 Administrators）拥有最高权限，可同时作为提交人和复核人。
    /// 库内为负时物理卡写 0、差额入挂账表 BS_BalanceArrears。
    /// 流程：preview 取三方值 → 提交生成待审批单 → 复核（Admin 可自审） → 执行（写卡/改库/记账/挂账同事务）。
    /// 与 NetCore 版 CardBalanceAdjustController 同名同签名，便于两套后端对齐。
    /// </summary>
    [RoutePrefix("api/card/balance-adjust")]
    public class BsBalanceAdjustController : ApiController
    {
        private static string CurrentUser()
        {
            return BsIdentity.CurrentUserNo() ?? string.Empty;
        }

        private static string ClientIp()
        {
            var context = System.Web.HttpContext.Current;
            if (context == null || context.Request == null) return string.Empty;
            return context.Request.UserHostAddress ?? string.Empty;
        }

        /// <summary>Admin 最高权限：账号 Admin 或 Administrators 角色，允许提交人与复核人相同。</summary>
        private static bool IsAdmin(SqlSession db, string userNo)
        {
            if (string.IsNullOrWhiteSpace(userNo)) return false;
            if (string.Equals(userNo.Trim(), "Admin", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                var roleNo = db.Scalar("SELECT TOP 1 Role_No FROM dbo.ST_UserInfo WHERE User_No = @u",
                    SqlSession.P("@u", userNo)) as string;
                return string.Equals((roleNo ?? string.Empty).Trim(), "Administrators", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>GET /preview：按人员取三方值试算。</summary>
        [HttpGet]
        [Route("preview")]
        [BsRequire("card:adjust:view")]
        public IHttpActionResult Preview([FromUri] int personId = 0, [FromUri] decimal? cardRead = null, [FromUri] string basis = null)
        {
            using (var db = SqlAccess.Open())
            {
                var preview = BalanceArrearsBiz.Preview(db, personId, string.Empty, cardRead ?? 0m, basis);
                return BsApi.Ok(preview);
            }
        }

        /// <summary>POST /preview：带读卡快照试算，服务端重算库内值，不信任前端金额。</summary>
        [HttpPost]
        [Route("preview")]
        [BsRequire("card:adjust:view")]
        public IHttpActionResult PreviewByCard(BalanceAdjustPreviewRequest request)
        {
            if (request == null || request.personId <= 0) return BsApi.BadRequest("请先读卡并选择人员");
            using (var db = SqlAccess.Open())
            {
                var preview = BalanceArrearsBiz.Preview(db, request.personId, request.cardNo ?? string.Empty, request.cardRead ?? 0m, request.basis);
                return BsApi.Ok(preview);
            }
        }

        /// <summary>GET /arrears：挂账列表（可按人员过滤）。</summary>
        [HttpGet]
        [Route("arrears")]
        [BsRequire("card:adjust:view")]
        public IHttpActionResult Arrears([FromUri] int? personId = null, [FromUri] byte? status = null)
        {
            using (var db = SqlAccess.Open())
            {
                var sql = @"SELECT ID_KEY AS idKey, Person_ID AS personId, Card_No AS cardNo,
       Arrears_Fund AS arrearsFund, Settled_Fund AS settledFund, Balance_Fund AS balanceFund,
       Status AS status, Source_Balance AS sourceBalance, Written_Balance AS writtenBalance,
       Adjust_Log_ID AS adjustLogId, Reason AS reason, Remark AS remark,
       Op_User AS opUser, Op_Time AS opTime, Settle_Time AS settleTime
  FROM dbo.BS_BalanceArrears WHERE 1 = 1";
                var parameters = new List<System.Data.SqlClient.SqlParameter>();
                if (personId.HasValue) { sql += " AND Person_ID = @p"; parameters.Add(SqlSession.P("@p", personId.Value)); }
                if (status.HasValue) { sql += " AND Status = @s"; parameters.Add(SqlSession.P("@s", status.Value)); }
                sql += " ORDER BY ID_KEY DESC";
                return BsApi.Ok(db.Query<BalanceArrearsRow>(sql, parameters.ToArray()));
            }
        }

        /// <summary>GET /orders：校准单列表。</summary>
        [HttpGet]
        [Route("orders")]
        [BsRequire("card:adjust:view")]
        public IHttpActionResult Orders([FromUri] byte? status = null, [FromUri] int page = 1, [FromUri] int pageSize = 20)
        {
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 || pageSize > 200 ? 20 : pageSize;
            using (var db = SqlAccess.Open())
            {
                var where = status.HasValue ? "WHERE Status = @s" : string.Empty;
                var pars = new List<System.Data.SqlClient.SqlParameter>
                {
                    SqlSession.P("@skip", (page - 1) * pageSize), SqlSession.P("@take", pageSize),
                };
                if (status.HasValue) pars.Add(SqlSession.P("@s", status.Value));
                var total = status.HasValue
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_BalanceAdjustOrder WHERE Status = @s", SqlSession.P("@s", status.Value))
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_BalanceAdjustOrder");
                var items = db.Query<BalanceAdjustOrder>(@"
SELECT * FROM (
SELECT ID_KEY AS idKey, Person_ID AS personId, Card_No AS cardNo, Basis AS basis,
       Card_Read AS cardRead, Card_Balance AS cardBalance, Write_Balance AS writeBalance,
       Arrears_Fund AS arrearsFund, Reason AS reason, Status AS status,
       Apply_User AS applyUser, Apply_Time AS applyTime,
       Approve_User AS approveUser, Approve_Time AS approveTime, Approve_Remark AS approveRemark,
       Execute_Time AS executeTime, Arrears_ID AS arrearsId, Request_No AS requestNo,
       ROW_NUMBER() OVER (ORDER BY ID_KEY DESC) AS __rn
  FROM dbo.BS_BalanceAdjustOrder
  " + where + @"
) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take", pars.ToArray());
                return BsApi.Ok(new { total, page, pageSize, items });
            }
        }

        /// <summary>POST /orders：提交校准申请（状态 0 待审批）。</summary>
        [HttpPost]
        [Route("orders")]
        [BsRequire("card:adjust:create")]
        public IHttpActionResult Apply(BalanceAdjustApplyRequest request)
        {
            if (request == null || request.personId <= 0) return BsApi.BadRequest("请先读卡并选择人员");
            var reason = (request.reason ?? string.Empty).Trim();
            if (reason.Length == 0) return BsApi.BadRequest("必须填写校准原因");
            var requestNo = (request.requestNo ?? string.Empty).Trim();
            if (requestNo.Length == 0) requestNo = ConsumeBiz.RequestId();

            var basis = string.IsNullOrWhiteSpace(request.basis) ? "CARD_BALANCE" : request.basis.Trim();
            if (basis != "CARD_BALANCE" && basis != "CARD_READ")
                return BsApi.BadRequest("校准基准只能是 CARD_BALANCE（以库为准）或 CARD_READ（以卡为准）");

            using (var db = SqlAccess.Open())
            {
                var preview = BalanceArrearsBiz.Preview(db, request.personId, request.cardNo ?? string.Empty, request.cardRead ?? 0m, basis);
                if (!preview.canWrite) return BsApi.Fail(HttpStatusCode.Conflict, "40921", preview.reason ?? "当前卡不能校准");

                var exist = db.QuerySingle<BalanceAdjustOrder>(
                    "SELECT ID_KEY AS idKey, Status AS status FROM dbo.BS_BalanceAdjustOrder WHERE Request_No = @r",
                    SqlSession.P("@r", ConsumeBiz.Cut(requestNo, 40)));
                if (exist != null) return BsApi.Ok(new { idKey = exist.idKey, status = exist.status, idempotent = true });

                // 同一人员同时只允许一张待复核/待执行的校准单，避免旧单快照覆盖新余额
                var activeCount = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_BalanceAdjustOrder
                                                 WHERE Person_ID = @p AND Status IN (0, 1)",
                    SqlSession.P("@p", request.personId));
                if (activeCount > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40920", "该人员已有待复核或待执行的校准单，请先处理完毕后再提交");

                var inserted = db.Scalar(@"
INSERT INTO dbo.BS_BalanceAdjustOrder
      (Person_ID, Card_No, Basis, Card_Read, Card_Balance, Write_Balance, Arrears_Fund,
       Reason, Status, Apply_User, Apply_Time, Request_No)
VALUES (@p, @cardNo, @basis, @read, @bal, @write, @arrears, @reason, 0, @user, GETDATE(), @req);
SELECT CAST(SCOPE_IDENTITY() AS BIGINT)",
                    SqlSession.P("@p", request.personId),
                    SqlSession.P("@cardNo", ConsumeBiz.Cut(preview.cardNo, 12)),
                    SqlSession.P("@basis", ConsumeBiz.Cut(preview.basis, 20)),
                    SqlSession.P("@read", preview.cardRead), SqlSession.P("@bal", preview.cardBalance),
                    SqlSession.P("@write", preview.writeBalance), SqlSession.P("@arrears", preview.arrearsFund),
                    SqlSession.P("@reason", ConsumeBiz.Cut(reason, 100)),
                    SqlSession.P("@user", ConsumeBiz.Cut(CurrentUser(), 20) ?? string.Empty),
                    SqlSession.P("@req", ConsumeBiz.Cut(requestNo, 40)));
                var idKey = inserted == null ? 0L : Convert.ToInt64(inserted, CultureInfo.InvariantCulture);
                return BsApi.Ok(new { idKey, status = 0, message = "校准申请已提交，等待复核" });
            }
        }

        /// <summary>POST /orders/{id}/decision：复核（通过/驳回）。Admin 可复核本人提交的单。</summary>
        [HttpPost]
        [Route("orders/{idKey:long}/decision")]
        [BsRequire("card:adjust:approve")]
        public IHttpActionResult Decision(long idKey, BalanceAdjustDecisionRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var user = CurrentUser();
            using (var db = SqlAccess.Open())
            {
                var order = db.QuerySingle<BalanceAdjustOrder>(
                    "SELECT ID_KEY AS idKey, Person_ID AS personId, Status AS status, Apply_User AS applyUser, Reason AS reason, Arrears_Fund AS arrearsFund FROM dbo.BS_BalanceAdjustOrder WHERE ID_KEY = @id",
                    SqlSession.P("@id", idKey));
                if (order == null) return BsApi.NotFound("校准单不存在");
                if (order.status != 0) return BsApi.Fail(HttpStatusCode.Conflict, "40909", "只有待审批的校准单可以处理");
                var isAdmin = IsAdmin(db, user);
                if (!isAdmin && string.Equals(order.applyUser, user, StringComparison.OrdinalIgnoreCase))
                    return BsApi.Fail(HttpStatusCode.Forbidden, "40302", "不能复核自己提交的校准单，请由其他人复核（Admin 可自审）");
                var remark = (request.approveRemark ?? string.Empty).Trim();
                var approved = request.approved == true;
                if (!approved && remark.Length == 0) return BsApi.BadRequest("驳回必须填写原因");

                db.Exec(@"UPDATE dbo.BS_BalanceAdjustOrder
                     SET Status = @status, Approve_User = @user, Approve_Time = GETDATE(), Approve_Remark = @remark
                   WHERE ID_KEY = @id AND Status = 0",
                    SqlSession.P("@status", approved ? 1 : 3),
                    SqlSession.P("@user", ConsumeBiz.Cut(user, 20) ?? string.Empty),
                    SqlSession.P("@remark", ConsumeBiz.Cut(remark, 200)),
                    SqlSession.P("@id", idKey));
                var adminSelfReview = isAdmin && string.Equals(order.applyUser, user, StringComparison.OrdinalIgnoreCase);
                return BsApi.Ok(new { idKey, status = approved ? 1 : 3, adminSelfReview, message = approved ? "已复核通过，可以执行" : "已驳回" });
            }
        }

        /// <summary>POST /orders/{id}/execute：执行校准（已通过状态，写卡凭据由前端回传）。</summary>
        [HttpPost]
        [Route("orders/{idKey:long}/execute")]
        [BsRequire("card:adjust:create")]
        public IHttpActionResult Execute(long idKey, BalanceAdjustExecuteRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求内容不能为空");
            var db = SqlAccess.Open();
            db.Begin();
            try
            {
                var order = db.QuerySingle<BalanceAdjustOrder>(
                    "SELECT ID_KEY AS idKey, Person_ID AS personId, Card_No AS cardNo, Basis AS basis, Card_Read AS cardRead, Card_Balance AS cardBalance, Write_Balance AS writeBalance, Arrears_Fund AS arrearsFund, Reason AS reason, Status AS status, Apply_User AS applyUser, Approve_User AS approveUser, Request_No AS requestNo FROM dbo.BS_BalanceAdjustOrder WHERE ID_KEY = @id",
                    SqlSession.P("@id", idKey));
                if (order == null) { db.Rollback(); return BsApi.NotFound("校准单不存在"); }
                if (order.status != 1) { db.Rollback(); return BsApi.Fail(HttpStatusCode.Conflict, "40909", "只有已通过的校准单可以执行"); }
                if (string.IsNullOrWhiteSpace(order.approveUser)) { db.Rollback(); return BsApi.Fail(HttpStatusCode.Conflict, "40910", "校准单未经复核，不能执行"); }

                // 防止旧单覆盖新余额：存在更新的校准单，或提交后库内余额已变化时，要求重新读卡提交
                var superseded = db.ScalarInt(@"SELECT COUNT(1) FROM dbo.BS_BalanceAdjustOrder
                                                WHERE Person_ID = @p AND ID_KEY > @id AND Status IN (0, 1, 2)",
                    SqlSession.P("@p", order.personId), SqlSession.P("@id", idKey)) > 0;
                if (superseded) { db.Rollback(); return BsApi.Fail(HttpStatusCode.Conflict, "40922", "已有更新的校准单，本单已过期，请重新读卡提交"); }

                var currentBalanceValue = db.Scalar("SELECT ISNULL(Card_Balance, 0) FROM dbo.ST_Card WHERE Person_ID = @p",
                    SqlSession.P("@p", order.personId));
                var currentBalance = currentBalanceValue == null ? 0m : Convert.ToDecimal(currentBalanceValue, CultureInfo.InvariantCulture);
                if (Math.Abs(currentBalance - order.cardBalance) > 0.01m)
                {
                    db.Rollback();
                    return BsApi.Fail(HttpStatusCode.Conflict, "40923",
                        "库内余额已变化（提交时 " + order.cardBalance.ToString("0.00", CultureInfo.InvariantCulture)
                        + "，当前 " + currentBalance.ToString("0.00", CultureInfo.InvariantCulture) + "），请重新读卡提交校准单");
                }

                var basis = string.IsNullOrWhiteSpace(order.basis) ? "CARD_BALANCE" : order.basis;
                var isCardBasis = basis == "CARD_READ";
                var preview = new BalanceAdjustPreview
                {
                    personId = order.personId, cardNo = order.cardNo ?? string.Empty, cardRead = order.cardRead,
                    cardBalance = order.cardBalance, writeBalance = order.writeBalance ?? 0m,
                    arrearsFund = order.arrearsFund, needsArrears = !isCardBasis && order.cardBalance < 0m,
                    basis = basis, targetBalance = isCardBasis ? order.cardRead : order.cardBalance,
                    adjustAmount = isCardBasis ? order.cardRead - order.cardBalance : 0m,
                    smallBalance = 0m,
                };

                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_FundLog WHERE Op_Type = 'BALANCE_ADJUST' AND Request_No = @r",
                        SqlSession.P("@r", order.requestNo ?? string.Empty)) > 0)
                {
                    db.Rollback();
                    return BsApi.Ok(new { idKey, idempotent = true, message = "该校准已执行" });
                }

                var voucher = FundBiz.VoucherNo(db, "ADJ");
                var logId = FundBiz.WriteLog(db, new FundLogEntry
                {
                    PersonId = order.personId, CardNo = order.cardNo, OpType = "BALANCE_ADJUST",
                    Amount = isCardBasis ? preview.adjustAmount : 0m,
                    BeforeBalance = order.cardBalance,
                    AfterBalance = isCardBasis ? preview.targetBalance : order.cardBalance,
                    VoucherNo = voucher, RequestNo = order.requestNo, Source = FundBiz.SourceWeb,
                    OpUser = ConsumeBiz.Cut(CurrentUser(), 20) ?? string.Empty, ClientIp = ClientIp(),
                    Remark = ConsumeBiz.Cut("余额校准(" + (isCardBasis ? "以卡为准" : "以库为准") + "):" + order.reason, 50),
                    Ext1 = order.applyUser, Ext2 = order.approveUser,
                });

                var arrearsId = BalanceArrearsBiz.Execute(db, preview, logId, order.reason ?? string.Empty, CurrentUser(), ClientIp(), voucher);

                db.Exec(@"UPDATE dbo.BS_BalanceAdjustOrder SET Status = 2, Execute_Time = GETDATE(), Exec_Log_ID = @logId, Arrears_ID = @arrearsId WHERE ID_KEY = @id",
                    SqlSession.P("@logId", logId), SqlSession.P("@arrearsId", arrearsId), SqlSession.P("@id", idKey));

                CardReaderBiz.Audit(db, new CardReaderAuditRequest
                {
                    CardNo = order.cardNo, PersonId = order.personId, Scene = "BALANCE_ADJUST",
                    Success = isCardBasis || request.cardWritten == true, RequestNo = order.requestNo,
                    Remark = ConsumeBiz.Cut(isCardBasis
                        ? "余额校准以卡为准，免写卡，库内对齐至 " + preview.targetBalance.ToString("0.00", CultureInfo.InvariantCulture)
                        : "余额校准写卡, 写入 " + (order.writeBalance ?? 0m).ToString("0.00", CultureInfo.InvariantCulture), 200),
                    ClientTime = DateTime.Now,
                }, CurrentUser(), ClientIp());

                db.Commit();
                return BsApi.Ok(new
                {
                    idKey, logId, arrearsId,
                    writeBalance = order.writeBalance, cardBalance = order.cardBalance,
                    arrearsFund = order.arrearsFund,
                    message = isCardBasis
                        ? "校准完成，库内已由 " + order.cardBalance.ToString("0.00", CultureInfo.InvariantCulture) + " 对齐至卡内 " + preview.targetBalance.ToString("0.00", CultureInfo.InvariantCulture) + " 元，原有挂账已结清"
                        : order.arrearsFund > 0m
                            ? "校准完成，卡内写 0，库内 " + order.cardBalance.ToString("0.00", CultureInfo.InvariantCulture) + " 元差额已挂账，后续充值优先冲抵"
                            : "校准完成，卡内余额已对齐库内余额",
                });
            }
            catch (Exception ex)
            {
                db.Rollback();
                return BsApi.ServerError("校准失败，数据库已回滚：" + ex.Message);
            }
            finally { db.Dispose(); }
        }
    }

    public sealed class BalanceAdjustPreviewRequest
    {
        public int personId { get; set; }
        public string cardNo { get; set; }
        public decimal? cardRead { get; set; }
        public string basis { get; set; }
    }

    public sealed class BalanceAdjustApplyRequest
    {
        public int personId { get; set; }
        public string cardNo { get; set; }
        public decimal? cardRead { get; set; }
        public string basis { get; set; }
        public string reason { get; set; }
        public string requestNo { get; set; }
    }

    public sealed class BalanceAdjustDecisionRequest
    {
        public bool approved { get; set; }
        public string approveRemark { get; set; }
    }

    public sealed class BalanceAdjustExecuteRequest
    {
        public bool cardWritten { get; set; }
        public string writeCardNo { get; set; }
    }

    public sealed class BalanceAdjustOrder
    {
        public long idKey { get; set; }
        public int personId { get; set; }
        public string cardNo { get; set; }
        public string basis { get; set; }
        public decimal cardRead { get; set; }
        public decimal cardBalance { get; set; }
        public decimal? writeBalance { get; set; }
        public decimal arrearsFund { get; set; }
        public string reason { get; set; }
        public byte status { get; set; }
        public string applyUser { get; set; }
        public DateTime? applyTime { get; set; }
        public string approveUser { get; set; }
        public DateTime? approveTime { get; set; }
        public string approveRemark { get; set; }
        public DateTime? executeTime { get; set; }
        public long arrearsId { get; set; }
        public string requestNo { get; set; }
    }
}

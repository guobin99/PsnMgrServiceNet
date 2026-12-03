using System;
using System.Linq;
using System.Net;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.Card
{
    /// <summary>
    /// 读写卡支撑接口（.NET Framework 版，与 NetCore 版 CardReaderController 一一对应）。
    /// 读卡器由操作员电脑上的浏览器通过 WebHID 直接驱动，服务端只下发参数、校验卡号、留审计。
    /// </summary>
    [RoutePrefix("api/card/reader")]
    public class BsCardReaderController : ApiController
    {
        private string CurrentUser
        {
            get { return BsIdentity.UserNo(User); }
        }

        private string ClientIp
        {
            get
            {
                var context = System.Web.HttpContext.Current;
                if (context == null || context.Request == null) return string.Empty;
                var forwarded = context.Request.Headers["X-Forwarded-For"];
                if (!string.IsNullOrWhiteSpace(forwarded)) return forwarded.Split(',')[0].Trim();
                return context.Request.UserHostAddress ?? string.Empty;
            }
        }

        /// <summary>GET api/card/reader/options：读卡器参数，登录即可获取。</summary>
        [HttpGet]
        [Route("options")]
        public IHttpActionResult Options()
        {
            if (string.IsNullOrWhiteSpace(CurrentUser)) return BsApi.Unauthorized(null);
            using (var db = SqlAccess.Open())
            {
                return BsApi.Ok(CardReaderBiz.Options(db));
            }
        }

        /// <summary>POST api/card/reader/verify：写卡前校验卡号。</summary>
        [HttpPost]
        [Route("verify")]
        public IHttpActionResult Verify(ReaderVerifyRequest request)
        {
            if (string.IsNullOrWhiteSpace(CurrentUser)) return BsApi.Unauthorized(null);
            if (request == null || string.IsNullOrWhiteSpace(request.cardNo)) return BsApi.BadRequest("请提供卡号");

            using (var db = SqlAccess.Open())
            {
                return BsApi.Ok(CardReaderBiz.Verify(db, request.cardNo));
            }
        }

        /// <summary>POST api/card/reader/audit：写卡审计。</summary>
        [HttpPost]
        [Route("audit")]
        public IHttpActionResult Audit(CardReaderAuditRequest request)
        {
            var userNo = CurrentUser;
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized(null);
            if (request == null) return BsApi.BadRequest("请求内容不能为空");

            using (var db = SqlAccess.Open())
            {
                var id = CardReaderBiz.Audit(db, request, userNo, ClientIp);
                return BsApi.Ok(new { id }, request.Success ? "写卡记录已保存" : "写卡失败记录已保存");
            }
        }

        /// <summary>GET api/card/reader/audits：写卡审计查询。</summary>
        [HttpGet]
        [Route("audits")]
        public IHttpActionResult Audits(string cardNo = null, int page = 1, int pageSize = 20)
        {
            if (string.IsNullOrWhiteSpace(CurrentUser)) return BsApi.Unauthorized(null);
            page = page < 1 ? 1 : page;
            pageSize = pageSize < 1 || pageSize > 200 ? 20 : pageSize;

            using (var db = SqlAccess.Open())
            {
                var skip = (page - 1) * pageSize;
                var total = string.IsNullOrWhiteSpace(cardNo)
                    ? db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_CardReaderOp")
                    : db.ScalarInt("SELECT COUNT(1) FROM dbo.BS_CardReaderOp WHERE RTRIM(Card_No) = @cardNo",
                        SqlSession.P("@cardNo", cardNo.Trim()));

                var filter = string.IsNullOrWhiteSpace(cardNo) ? string.Empty : "WHERE RTRIM(Card_No) = @cardNo";
                // 分页用 ROW_NUMBER（SQL Server 2008 R2 不支持 OFFSET/FETCH）
                var sql = @"
SELECT * FROM (
SELECT ID_KEY        AS idKey,
       Scene         AS scene,
       Card_No       AS cardNo,
       Person_ID     AS personId,
       Card_SN       AS uid,
       Success       AS success,
       Step_Count    AS stepCount,
       Steps         AS steps,
       Request_No    AS requestNo,
       Op_User       AS opUser,
       Op_Time       AS opTime,
       Client_IP     AS clientIp,
       Remark        AS remark,
       ROW_NUMBER() OVER (ORDER BY ID_KEY DESC) AS __rn
  FROM dbo.BS_CardReaderOp " + filter + @"
) t WHERE t.__rn BETWEEN @skip + 1 AND @skip + @take";

                var items = string.IsNullOrWhiteSpace(cardNo)
                    ? db.Query<ReaderAuditRow>(sql, SqlSession.P("@skip", skip), SqlSession.P("@take", pageSize))
                    : db.Query<ReaderAuditRow>(sql, SqlSession.P("@cardNo", cardNo.Trim()), SqlSession.P("@skip", skip), SqlSession.P("@take", pageSize));

                return BsApi.Ok(new { total, page, pageSize, items = items.ToList() });
            }
        }
    }

    public class ReaderVerifyRequest
    {
        public string cardNo { get; set; }
        public string scene { get; set; }
    }

    public class ReaderAuditRow
    {
        public long idKey { get; set; }
        public string scene { get; set; }
        public string cardNo { get; set; }
        public int? personId { get; set; }
        public string uid { get; set; }
        public bool success { get; set; }
        public int stepCount { get; set; }
        public string steps { get; set; }
        public string requestNo { get; set; }
        public string opUser { get; set; }
        public DateTime? opTime { get; set; }
        public string clientIp { get; set; }
        public string remark { get; set; }
    }
}

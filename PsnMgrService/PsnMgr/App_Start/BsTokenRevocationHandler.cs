using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr
{
    /// <summary>
    /// 令牌白名单校验：请求携带 BS 签发的 TokenId 时，要求 BS_AuthToken 中存在且未吊销。
    /// 注销、改密、重置密码后令牌立即失效，无需等待 JWT 自然过期。
    /// 不含 TokenId 的历史令牌（如移动端）不受影响。
    /// </summary>
    public class BsTokenRevocationHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var authorization = request.Headers.Authorization;
            if (authorization == null
                || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(authorization.Parameter))
            {
                return base.SendAsync(request, cancellationToken);
            }

            string tokenId = null;
            try
            {
                var handler = new JwtSecurityTokenHandler();
                if (handler.CanReadToken(authorization.Parameter))
                {
                    var jwt = handler.ReadJwtToken(authorization.Parameter);
                    var claim = jwt.Claims.FirstOrDefault(c => c.Type == "TokenId");
                    if (claim != null) tokenId = claim.Value;
                }
            }
            catch (Exception ex)
            {
                // 令牌格式异常交给后续认证环节处理
                log4net.LogManager.GetLogger("BsToken").Debug("解析令牌失败", ex);
            }

            if (string.IsNullOrWhiteSpace(tokenId))
            {
                return base.SendAsync(request, cancellationToken);
            }

            try
            {
                using (var bs = new BsDbContext())
                {
                    var row = bs.BS_AuthToken.AsNoTracking()
                        .FirstOrDefault(t => t.Token_ID == tokenId);
                    if (row == null || row.Revoked)
                    {
                        return Task.FromResult(BsApi.Response(HttpStatusCode.Unauthorized, "40101", "令牌已注销，请重新登录"));
                    }
                }
            }
            catch (Exception ex)
            {
                // 数据库不可用时放行，交由后续环节与业务查询暴露问题
                log4net.LogManager.GetLogger("BsToken").Warn("令牌状态校验失败", ex);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}

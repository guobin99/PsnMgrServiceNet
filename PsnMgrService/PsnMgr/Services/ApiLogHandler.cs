using log4net;
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PsnMgr
{
    public class ApiLogHandler : DelegatingHandler
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ApiLogHandler));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // 获取客户端 IP（兼容代理）
            string clientIp = GetClientIp(request);
            string userAgent = request.Headers.UserAgent?.ToString();
            string user = HttpContext.Current?.User?.Identity?.Name ?? "Anonymous";

            // 请求开始时间
            var stopwatch = Stopwatch.StartNew();

            // 记录请求开始（可选：记录请求体内容）
            log.InfoFormat("Request Start: {0} {1} | IP: {2} | User: {3} | UA: {4}",
                request.Method, request.RequestUri, clientIp, user, userAgent);

            // 如果需要记录请求体（注意：RequestBody 可能只能读取一次，需启用缓冲）
            string requestBody = null;
            if (request.Content != null && ShouldLogBody(request))
            {
                requestBody = await request.Content.ReadAsStringAsync();
                log.DebugFormat("Request Body: {0}", requestBody);
            }

            // 执行业务管道
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);

            stopwatch.Stop();

            // 记录响应
            string responseBody = null;
            if (response.Content != null && ShouldLogBody(response))
            {
                responseBody = await response.Content.ReadAsStringAsync();
                log.DebugFormat("Response Body: {0}", responseBody);
            }

            log.InfoFormat("Request End: {0} {1} - Status: {2} - Duration: {3}ms",
                request.Method, request.RequestUri, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            return response;
        }

        private string GetClientIp(HttpRequestMessage request)
        {
            if (request.Properties.ContainsKey("MS_HttpContext"))
            {
                var ctx = request.Properties["MS_HttpContext"] as HttpContextBase;
                if (ctx != null)
                    return ctx.Request.UserHostAddress;
            }
            else if (HttpContext.Current != null)
            {
                return HttpContext.Current.Request.UserHostAddress;
            }
            return "unknown";
        }

        private bool ShouldLogBody(HttpRequestMessage request)
        {
            // 只对 JSON 或表单数据记录，避免记录文件上传等大内容
            var contentType = request.Content?.Headers.ContentType?.MediaType;
            return contentType != null && (contentType.Contains("json") || contentType.Contains("x-www-form-urlencoded"));
        }

        private bool ShouldLogBody(HttpResponseMessage response)
        {
            var contentType = response.Content?.Headers.ContentType?.MediaType;
            return contentType != null && contentType.Contains("json");
        }
    }
}
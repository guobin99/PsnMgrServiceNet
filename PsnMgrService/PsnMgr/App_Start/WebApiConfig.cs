using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Http;

namespace PsnMgr
{
    public static class WebApiConfig
    {
        public static void Register(HttpConfiguration config)
        {
            // 注册全局日志消息处理程序
            config.MessageHandlers.Add(new ApiLogHandler());

            // BS 令牌白名单校验：注销/改密后令牌立即失效
            config.MessageHandlers.Add(new BsTokenRevocationHandler());

            // Web API 配置和服务

            // Web API 路由
            config.MapHttpAttributeRoutes();

            config.Routes.MapHttpRoute(
                name: "DefaultApi",
                routeTemplate: "api/{controller}/{id}",
                defaults: new { id = RouteParameter.Optional }
            );

            // 强制返回 JSON，移除 XML 格式化器
            config.Formatters.Remove(config.Formatters.XmlFormatter);

            // --- 新增：全局注册 Authorization 过滤器 ---
            // 这会使得所有 Web API 控制器默认都需要认证
            config.Filters.Add(new AuthorizeAttribute());
            // --- 结束新增 ---
        }
    }
}

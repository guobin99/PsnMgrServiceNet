using Microsoft.Owin;
using Microsoft.Owin.Security;
using Microsoft.Owin.Security.Jwt;
using Microsoft.Owin.Security.OAuth;
using Owin;
using Microsoft.Owin.Cors;
using System;
using System.Configuration;
using System.Text;
using System.Threading.Tasks;
using Microsoft.IdentityModel.Tokens;

[assembly: OwinStartup(typeof(PsnMgr.Startup))]

namespace PsnMgr
{
    public class Startup
    {
        // 从 Web.config 读取 JWT 配置
        private static readonly string SecretKey = ConfigurationManager.AppSettings["JwtSecretKey"];
        private static readonly string Issuer = ConfigurationManager.AppSettings["JwtIssuer"];
        private static readonly string Audience = ConfigurationManager.AppSettings["JwtAudience"];

        public void Configuration(IAppBuilder app)
        {
            // 允许所有跨域请求
            app.UseCors(CorsOptions.AllowAll);

            // 配置 JWT 认证
            app.UseJwtBearerAuthentication(new JwtBearerAuthenticationOptions
            {
                AuthenticationMode = AuthenticationMode.Active,
                TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = Issuer,
                    ValidateAudience = true,
                    ValidAudience = Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SecretKey)),
                    ValidateLifetime = true,      // 检查 Token 是否过期
                    ClockSkew = TimeSpan.Zero     // 允许的时钟偏差，设为0更严格
                }
            });

            // 可选的：如果你还想支持 OAuth2 的资源所有者密码模式（方便生成 Token）
            // 这里我们单独写一个 Token 控制器，不使用 OAuthAuthorizationServerMiddleware
            // 因此不需要 app.UseOAuthAuthorizationServer()
        }
    }
}
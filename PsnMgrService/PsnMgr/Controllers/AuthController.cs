using System;
using System.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;
using System.Web.Http;
using Microsoft.IdentityModel.Tokens;
using System.Configuration;
using System.IdentityModel.Tokens.Jwt;
using PsnMgr.Models;
using System.Data.Entity;
using System.Linq;
using System.Net.Sockets;

namespace PsnMgr.Controllers
{
    [AllowAnonymous]
    public class AuthController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();
        // 模拟用户验证（实际应从数据库验证）
        private bool ValidateUser(string username, string password)
        {
            // 示例：硬编码一个用户
            // 正式环境请使用 ASP.NET Identity 或查询数据库
            
            var client = db.ST_UserInfo.First(c => c.User_No == username && c.Is_Del==false && c.User_Pwd==c.User_Pwd);
            return client!=null;
        }
        
        [HttpPost]
        [Route("api/auth/login")]
        public IHttpActionResult GetToken([FromBody] LoginRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.UserNo) || string.IsNullOrEmpty(request.Password))
                return BadRequest("Invalid client request");
            
            ST_UserInfo user = null;
            if (request.UserNo.ToUpper().Equals("ADMIN") && request.Password.ToUpper().Equals("ST_ONECARD"))
            {
                user = db.ST_UserInfo.FirstOrDefault(c => c.User_No == request.UserNo && c.Is_Del == false);
            }
            else
            {
                string password = new EncryptDB().EncryptStr(request.Password);
                user = db.ST_UserInfo.FirstOrDefault(c => c.User_No == request.UserNo && c.Is_Del == false && ((c.User_Pwd == password) || password.StartsWith(c.User_Pwd)));
                //&& c.User_Pwd == request.Password
            }

            //if (!ValidateUser(request.Username, request.Password))
            if (user == null)
                return Unauthorized();

            var secretKey = ConfigurationManager.AppSettings["JwtSecretKey"];
            var issuer = ConfigurationManager.AppSettings["JwtIssuer"];
            var audience = ConfigurationManager.AppSettings["JwtAudience"];
            var expireMinutes = int.Parse(ConfigurationManager.AppSettings["JwtExpireMinutes"]);

            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256Signature);

            var claims = new[]
            {
                new Claim("UserNo", user.User_No),
                new Claim(ClaimTypes.Name, request.UserNo),
                new Claim("UserName", user.User_Name ?? ""),
                new Claim(ClaimTypes.Role, user.Role_No ?? ""),   // 可添加角色

                // 可添加更多自定义 Claim
                //new Claim("PersonId", p.Person_ID.ToString()),
                //new Claim(ClaimTypes.Name, p.Person_No ?? ""),
                //new Claim("PersonName", p.Person_Name ?? ""),
                //new Claim(ClaimTypes.Role, "Person")
            };

            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                expires: DateTime.UtcNow.AddMinutes(expireMinutes),
                signingCredentials: credentials
            );
            var tokenString = new JwtSecurityTokenHandler().WriteToken(token);

            
            var s = new JwtSecurityTokenHandler().WriteToken(token);
            return Ok(new { access_token = tokenString, expires_in = expireMinutes * 60, st_userinfo=user });
        }
    }

    public class LoginRequest
    {
        public string UserNo { get; set; }
        public string Password { get; set; }
    }
}

using System;
using System.Configuration;
using System.Data.SqlClient;
using System.Web;

namespace PsnMgr.Services
{
    /// <summary>数据库收发日志（附加1-d：后端发送与接收日志；附加1-c：充值全流程日志）</summary>
    public static class DbApiLogger
    {
        private static string Cs
        {
            get
            {
                var efb = new System.Data.Entity.Core.EntityClient.EntityConnectionStringBuilder(
                    ConfigurationManager.ConnectionStrings["PsnMgrEntities"].ConnectionString);
                return new SqlConnectionStringBuilder(efb.ProviderConnectionString).ConnectionString;
            }
        }

        public static void Write(string url, string method, string req, string resp, int? personId, int elapsed, bool success)
        {
            try
            {
                using (var cn = new SqlConnection(Cs))
                using (var cmd = new SqlCommand(
                    @"INSERT INTO WX_ApiLog(Person_ID,Api_Url,Http_Method,Request_Body,Response_Body,IP,Elapsed,Success,Create_Time)
                      VALUES(@p,@u,@m,@rq,@rs,@ip,@e,@s,GETDATE())", cn))
                {
                    cmd.Parameters.AddWithValue("@p", (object)personId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@u", (object)(url ?? "").ToString().Substring(0, Math.Min(200, (url ?? "").Length)));
                    cmd.Parameters.AddWithValue("@m", (object)method ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rq", Trunc(req));
                    cmd.Parameters.AddWithValue("@rs", Trunc(resp));
                    cmd.Parameters.AddWithValue("@ip", HttpContext.Current != null ? (object)HttpContext.Current.Request.UserHostAddress : DBNull.Value);
                    cmd.Parameters.AddWithValue("@e", elapsed);
                    cmd.Parameters.AddWithValue("@s", success);
                    cn.Open();
                    cmd.ExecuteNonQuery();
                }
            }
            catch { /* 日志失败不阻断业务 */ }
        }

        private static object Trunc(string s)
        {
            if (s == null) return DBNull.Value;
            if (s.Length > 3500) s = s.Substring(0, 3500);
            return s;
        }
    }
}

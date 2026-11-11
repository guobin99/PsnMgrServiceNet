using System;
using System.Configuration;
using System.Data.SqlClient;

namespace PsnMgr.Services
{
    /// <summary>站内消息：业务事件自动推送（充值到账/订餐成功/访客审批等），存 WX_Message</summary>
    public static class MobileMessageService
    {
        private static string Cs => new System.Data.Entity.Core.EntityClient.EntityConnectionStringBuilder(
            ConfigurationManager.ConnectionStrings["PsnMgrEntities"].ConnectionString).ProviderConnectionString;

        public static void Push(int personId, string type, string title, string content)
        {
            try
            {
                using (var cn = new SqlConnection(Cs))
                using (var cmd = new SqlCommand(
                    "INSERT INTO WX_Message(Person_ID, Msg_Type, Title, Content) VALUES (@p,@t,@ti,@c)", cn))
                {
                    cmd.Parameters.AddWithValue("@p", personId);
                    cmd.Parameters.AddWithValue("@t", (object)type ?? "system");
                    cmd.Parameters.AddWithValue("@ti", (object)title ?? "");
                    cmd.Parameters.AddWithValue("@c", (object)content ?? "");
                    cn.Open();
                    cmd.ExecuteNonQuery();
                }
                // 微信推送：服务号模板消息 + 小程序订阅消息（未配置模板ID或未订阅时静默跳过）
                WeChatTemplateService.PushTemplate(personId, type ?? "system", title, content);
            }
            catch { /* 消息失败不影响业务 */ }
        }
    }
}

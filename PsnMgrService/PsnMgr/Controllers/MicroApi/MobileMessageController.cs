using PsnMgr.Models;
using System;
using System.Data.SqlClient;
using System.Linq;
using System.Security.Claims;
using System.Web.Http;

namespace PsnMgr.Controllers.Api
{
    /// <summary>消息中心（WX_Message）：列表 / 单条已读 / 全部已读</summary>
    [Authorize, RoutePrefix("api/m/message")]
    public class MobileMessageController : ApiController
    {
        private int Pid => int.Parse((User as ClaimsPrincipal).Claims.First(c => c.Type == "PersonId").Value);

        [HttpGet, Route("list")]
        public IHttpActionResult List(int page = 1, int size = 50)
        {
            if (page < 1) page = 1;
            if (size < 1) size = 50;

            int start = (page - 1) * size + 1;
            int end = page * size;

            var sql = @"
        SELECT ID_KEY, Msg_Type, Title, Content, Is_Read, Create_Time
        FROM (
            SELECT ID_KEY, Msg_Type, Title, Content, Is_Read, Create_Time,
                   ROW_NUMBER() OVER (ORDER BY Create_Time DESC) AS RowNum
            FROM WX_Message
            WHERE Person_ID = @p0
        ) AS T
        WHERE T.RowNum BETWEEN @p1 AND @p2
        ORDER BY T.Create_Time DESC";

            var rows = new PsnMgrEntities().Database.SqlQuery<MessageRow>(
                sql,
                new SqlParameter("@p0", Pid),
                new SqlParameter("@p1", start),
                new SqlParameter("@p2", end)).ToList();

            return Ok(rows.Select(x => new
            {
                id = x.ID_KEY.ToString(),
                type = x.Msg_Type ?? "system",
                title = x.Title ?? "",
                content = x.Content ?? "",
                time = x.Create_Time.ToString("yyyy-MM-dd HH:mm"),
                read = x.Is_Read,
            }).ToList());
        }

        [HttpPost, Route("read")]
        public IHttpActionResult Read([FromBody] MessageReadReq req)
        {
            long id;
            if (req == null || !long.TryParse(req.id, out id)) return BadRequest("参数错误");
            new PsnMgrEntities().Database.ExecuteSqlCommand(
                "UPDATE WX_Message SET Is_Read = 1 WHERE ID_KEY = @p0 AND Person_ID = @p1", id, Pid);
            return Ok(new { success = true });
        }

        [HttpPost, Route("readall")]
        public IHttpActionResult ReadAll()
        {
            new PsnMgrEntities().Database.ExecuteSqlCommand(
                "UPDATE WX_Message SET Is_Read = 1 WHERE Person_ID = @p0", Pid);
            return Ok(new { success = true });
        }

        public class MessageRow
        {
            public long ID_KEY { get; set; }
            public string Msg_Type { get; set; }
            public string Title { get; set; }
            public string Content { get; set; }
            public bool Is_Read { get; set; }
            public DateTime Create_Time { get; set; }
        }
    }
    public class MessageReadReq { public string id { get; set; } }
}

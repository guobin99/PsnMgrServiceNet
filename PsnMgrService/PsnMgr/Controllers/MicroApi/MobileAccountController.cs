using PsnMgr.Models;
using PsnMgr.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Web.Http;

namespace PsnMgr.Controllers.Api
{
    /// <summary>移动端帐户服务（资料/改密/换手机号/充值记录/消费记录）</summary>
    [Authorize, RoutePrefix("api/m/account")]
    public class MobileAccountController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();
        private int Pid => int.Parse((User as ClaimsPrincipal).Claims.First(c => c.Type == "PersonId").Value);

        /// <summary>
        /// 充值记录报表（ST_SupplyFund）：
        ///   Supply_Date 充值时间、Supply_Fund 充值金额、Card_Balance 充值前账户余额（注意：是充值前余额）、
        ///   Out_Trade_No 微信商户单号（为空=刷卡充值，非空=微信充值）。
        /// 查询逻辑与 /api/m/account/consumptions 保持一致：按 Supply_Date 时间区间过滤（默认近30天），
        /// 返回结构也与消费记录对齐（beforeFund / balance 分别对应充值前、充值后余额）。
        /// </summary>
        [HttpGet, Route("rechargerecords")]
        public IHttpActionResult RechargeRecords(string bgn = "", string end = "", int page = 1, int size = 20)
        {
            DateTime dtBgn = ParseDate(bgn, DateTime.Now.AddDays(-30));
            DateTime dtEnd = ParseDate(end, DateTime.Now).AddDays(1);
            if (dtBgn > dtEnd) return Ok(new List<object>());

            var rows = db.ST_SupplyFund.Where(s => s.Person_ID == Pid
                    && s.Supply_Date >= dtBgn && s.Supply_Date <= dtEnd)
                .OrderByDescending(s => s.Supply_Date).Skip((page - 1) * size).Take(size)
                .ToList();

            var q = rows.Select(s => new
            {
                id = s.ID_KEY,
                time = s.Supply_Date,
                amount = s.Supply_Fund,
                // Card_Balance 为充值前余额；充值后 = 充值前 + 充值金额（与消费记录 beforeFund/balance 对齐）
                beforeFund = s.Card_Balance ?? 0,
                balance = (s.Card_Balance ?? 0) + (s.Supply_Fund),
                // out_trade_no 非空 → 微信充值；为空 → 刷卡充值
                channel = string.IsNullOrEmpty(s.Out_Trade_No) ? "刷卡充值" : "微信充值",
                outTradeNo = s.Out_Trade_No,
                remark = s.Remark
            }).ToList();
            return Ok(q);
        }

        /// <summary>
        /// 消费记录报表（XF_Consume）：
        ///   Consume_Time 消费时间、Consume_Fund 消费金额、Card_Balance 消费后账户余额、
        ///   Repast_No 餐别编号（名称取 SF_Repast.Repast_Name）、COM_No 订单号、
        ///   MOC_No 机器编号（名称取 ST_MOC.MOC_Name）。
        /// 订餐记录不在此返回，见 /api/m/canteen/myorders。
        /// </summary>
        [HttpGet, Route("consumptions")]
        public IHttpActionResult Consumptions(string bgn = "", string end = "", int page = 1, int size = 20)
        {
            DateTime dtBgn = ParseDate(bgn, DateTime.Now.AddDays(-30));
            DateTime dtEnd = ParseDate(end, DateTime.Now).AddDays(1);
            if (dtBgn > dtEnd) return Ok(new List<object>());

            var repasts = db.SF_Repast.ToDictionary(r => r.Repast_No, r => r.Repast_Name);
            var mocNames = db.ST_MOC.ToDictionary(m => m.MOC_No, m => m.MOC_Name);

            var rows = db.XF_Consume.Where(x => x.Person_ID == Pid
                    && x.Consume_Time >= dtBgn && x.Consume_Time <= dtEnd)
                .OrderByDescending(x => x.Consume_Time).Skip((page - 1) * size).Take(size)
                .ToList();

            var q = rows.Select(x => new
            {
                id = x.ID_KEY,
                time = x.Consume_Time,
                amount = x.Consume_Fund,
                beforeFund = x.Before_Fund,
                balance = x.Card_Balance,
                repastNo = x.Repast_No,
                repastName = RepastNameOf(x.Repast_No, repasts) ?? x.Repast_No,
                orderNo = x.COM_No,
                mocNo = x.MOC_No,
                mocName = MocNameOf(x.MOC_No, mocNames),
                area = x.System_No,
                consumeMode = x.Consume_Mode,
                dataType = x.Data_Type,
                remark = x.Remark
            }).ToList();
            return Ok(q);
        }

        private static string RepastNameOf(string repastNo, Dictionary<string, string> map)
        {
            string name;
            if (!string.IsNullOrEmpty(repastNo) && map.TryGetValue(repastNo, out name)) return name;
            return null;
        }

        private static string MocNameOf(string mocNo, Dictionary<string, string> map)
        {
            string name;
            if (!string.IsNullOrEmpty(mocNo) && map.TryGetValue(mocNo, out name)) return name;
            return null;
        }

        private DateTime ParseDate(string s, DateTime def)
        {
            DateTime d;
            return DateTime.TryParse(s, out d) ? d : def;
        }

        /// <summary>修改帐户密码（验证旧 Card_Password）</summary>
        [HttpPost, Route("changepwd")]
        public IHttpActionResult ChangePwd([FromBody] ChangePwdReq req)
        {
            if (req == null || string.IsNullOrEmpty(req.newPassword) || req.newPassword.Length < 4)
                return Ok(new { success = false, msg = "新密码至少4位" });
            var c = db.ST_Card.FirstOrDefault(x => x.Person_ID == Pid);
            if (c == null) return NotFound();
            if (c.Card_Password != new EncryptDB().EncryptStr(req.oldPassword))
                return Ok(new { success = false, msg = "原密码错误" });
            c.Card_Password = new EncryptDB().EncryptStr(req.newPassword);
            c.Update_Time = DateTime.Now;
            db.SaveChanges();
            return Ok(new { success = true });
        }

        /// <summary>挂失/解挂：校验帐户密码后更新 ST_Card.Card_State（0=正常 1=挂失）</summary>
        [Authorize, HttpPost, Route("lockcard")]
        public IHttpActionResult LockCard([FromBody] LockCardReq req)
        {
            if (req == null || string.IsNullOrEmpty(req.password))
                return Ok(new { success = false, msg = "请输入密码" });
            var c = db.ST_Card.FirstOrDefault(x => x.Person_ID == Pid);
            if (c == null) return NotFound();
            if (c.Card_Password != new EncryptDB().EncryptStr(req.password))
                return Ok(new { success = false, msg = "密码校验失败" });
            bool lockAction = string.Equals(req.action, "lock", StringComparison.OrdinalIgnoreCase);
            c.Card_State = lockAction ? (byte)1 : (byte)0;
            c.Update_Time = DateTime.Now;
            db.SaveChanges();
            return Ok(new { success = true, status = lockAction ? "locked" : "normal" });
        }

        /// <summary>换绑手机号（短信验证，附加2）</summary>
        [HttpPost, Route("changephone")]
        public IHttpActionResult ChangePhone([FromBody] ChangePhoneReq req)
        {
            if (req == null || !AliyunSmsService.Verify(req.mobile, req.code, "changephone"))
                return Ok(new { success = false, msg = "验证码错误" });
            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == Pid);
            if (p == null) return NotFound();
            p.mobile = req.mobile; p.update_time = DateTime.Now;
            db.SaveChanges();
            return Ok(new { success = true });
        }

        /// <summary>重置帐户密码：短信验证码 + 身份证号核验（ST_Person.id_number）</summary>
        [AllowAnonymous, HttpPost, Route("resetpwd")]
        public IHttpActionResult ResetPwd([FromBody] ResetPwdReq req)
        {
            if (req == null || string.IsNullOrEmpty(req.newPassword) || req.newPassword.Length < 4)
                return Ok(new { success = false, msg = "新密码至少4位" });
            if (!AliyunSmsService.Verify(req.mobile, req.code, "resetpwd"))
                return Ok(new { success = false, msg = "验证码错误或已过期" });
            var p = db.ST_Person.FirstOrDefault(x => x.mobile == req.mobile && !x.Is_Del);
            if (p == null) return Ok(new { success = false, msg = "该手机号未登记" });
            if (!string.Equals((p.id_number ?? "").Trim(), (req.idNumber ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return Ok(new { success = false, msg = "身份证号核验不通过" });
            var c = db.ST_Card.FirstOrDefault(x => x.Person_ID == p.Person_ID);
            if (c == null) return NotFound();
            c.Card_Password = new EncryptDB().EncryptStr(req.newPassword);
            c.Update_Time = DateTime.Now;
            db.SaveChanges();
            return Ok(new { success = true });
        }
    }
    public class ResetPwdReq { public string mobile { get; set; } public string code { get; set; } public string idNumber { get; set; } public string newPassword { get; set; } }
    public class ChangePwdReq { public string oldPassword { get; set; } public string newPassword { get; set; } }
    public class LockCardReq { public string action { get; set; } public string password { get; set; } }
    public class ChangePhoneReq { public string mobile { get; set; } public string code { get; set; } }
}

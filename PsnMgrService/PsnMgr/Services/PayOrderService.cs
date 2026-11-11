using PsnMgr.Models;
using System;
using System.Configuration;
using System.Data.SqlClient;
using System.Linq;
using System.Runtime.Remoting.Metadata.W3cXsd2001;

namespace PsnMgr.Services
{
    /// <summary>
    /// 充值订单落库服务（附加1-b/c、附加4）
    /// 成功：ST_Card.Card_Balance 增加 + ST_SupplyFund / ST_SupplyFundHistory 写入（Out_Trade_No 关联）
    /// 全程：WX_RechargeLog 记录每一笔（无论成败）
    /// </summary>
    public class PayOrderService
    {
        public class RechargeLogInfo
        {
            public int? PersonId { get; set; }
            public decimal? Fund { get; set; }
            public string Status { get; set; }
        }

        private static string Cs => new System.Data.Entity.Core.EntityClient.EntityConnectionStringBuilder(
            ConfigurationManager.ConnectionStrings["PsnMgrEntities"].ConnectionString).ProviderConnectionString;

        /// <summary>支付成功入账（幂等：同一 Out_Trade_No 只入账一次）</summary>
        public static string MarkPaid(int personId, string outTradeNo, string transactionId, decimal fund, string remark)
        {
            if (string.IsNullOrWhiteSpace(outTradeNo))
            {
                UpdateLog(personId, outTradeNo, transactionId, fund, "NO_TRADE_NO", null, "商户单号为空");
                return "NO_TRADE_NO";
            }
            if (fund <= 0)
            {
                UpdateLog(personId, outTradeNo, transactionId, fund, "BAD_AMOUNT", null, "入账金额无效");
                return "BAD_AMOUNT";
            }
            if (personId <= 0) { UpdateLog(null, outTradeNo, transactionId, fund, "NO_PERSON", null, "无法确定人员"); return "NO_PERSON"; }
            using (var db = new PsnMgrEntities())
            using (var tx = db.Database.BeginTransaction())
            {
                // Out_Trade_No 为 DB 列（update.sql 添加），按商户单号做幂等。
                // UPDLOCK+HOLDLOCK：并发到达的「异步通知」与「前端查询兜底」只能有一个进入入账分支，
                // 否则两边都查到 0 会重复给 ST_Card 加钱。
                int dup = db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ST_SupplyFund WITH (UPDLOCK, HOLDLOCK) WHERE Out_Trade_No = @p0",
                    outTradeNo ?? "").First();
                if (dup > 0) { tx.Commit(); UpdateLog(personId, outTradeNo, transactionId, fund, "SUCCESS", null, null); return "OK"; }
                var card = db.ST_Card.FirstOrDefault(c => c.Person_ID == personId);
                if (card == null) { tx.Rollback(); UpdateLog(personId, outTradeNo, transactionId, fund, "NO_CARD", null, "未找到帐户"); return "NO_CARD"; }
                decimal before = card.Card_Balance;
                card.Card_Balance = before + fund;                 // 附加4：充值后余额增加
                card.Update_Time = DateTime.Now;
                db.ST_SupplyFund.Add(new ST_SupplyFund
                {
                    Person_ID = personId, Supply_Date = DateTime.Now, Supply_Fund = fund,
                    Card_Balance = before, MOC_No = "WX", Data_Type = 1,
                    User_No = "WECHAT", Remark = remark,
                    // 关键：必须写入商户单号，否则上面的幂等判重永远查不到，通知+查询会重复入账
                    Out_Trade_No = outTradeNo
                });
                //db.ST_SupplyFundHistory.Add(new ST_SupplyFundHistory
                //{
                //    Person_ID = personId, Supply_Date = DateTime.Now, Supply_Fund = fund,
                //    Card_Balance = card.Card_Balance, MOC_No = "WX", Data_Type = 1,
                //    User_No = "WECHAT", Remark = remark + " [" + outTradeNo + "]"
                //});
                db.SaveChanges();
                tx.Commit();
                UpdateLog(personId, outTradeNo, transactionId, fund, "SUCCESS", null, null);
                // 站内消息：充值到账
                MobileMessageService.Push(personId, "recharge", "充值到账",
                    string.Format("您的帐户成功充值 {0:0.00} 元，当前余额 {1:0.00} 元（单号 {2}）", fund, card.Card_Balance, outTradeNo));
                return "OK";
            }
        }

        public static void UpdateLog(int? personId, string outTradeNo, string txnId, decimal? fund,
            string status, string errCode, string errMsg,
            string rawSend = null, string rawRecv = null, string channel = null, string tradeType = null)
        {
            try
            {
                using (var cn = new SqlConnection(Cs))
                using (var cmd = new SqlCommand(
                    @"IF EXISTS(SELECT 1 FROM WX_RechargeLog WHERE Out_Trade_No=@o)
                        UPDATE WX_RechargeLog SET Person_ID=ISNULL(@p,Person_ID),Status=@st,Transaction_Id=ISNULL(@t,Transaction_Id),
                          Total_Fee=ISNULL(@f,Total_Fee),Err_Code=ISNULL(@ec,Err_Code),Err_Msg=ISNULL(@em,Err_Msg),
                          Trade_Type=ISNULL(@tt,Trade_Type),Channel=ISNULL(@ch,Channel),
                          Raw_Send=ISNULL(@rs,Raw_Send),Raw_Recv=ISNULL(@rr,Raw_Recv),Update_Time=GETDATE()
                        WHERE Out_Trade_No=@o
                      ELSE
                        INSERT INTO WX_RechargeLog(Person_ID,Out_Trade_No,Transaction_Id,Total_Fee,Status,Err_Code,Err_Msg,Trade_Type,Channel,Raw_Send,Raw_Recv)
                        VALUES(@p,@o,@t,@f,@st,@ec,@em,@tt,@ch,@rs,@rr)", cn))
                {
                    cmd.Parameters.AddWithValue("@p", (object)personId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@o", outTradeNo ?? "");
                    cmd.Parameters.AddWithValue("@t", (object)txnId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@f", (object)fund ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@st", status ?? "");
                    cmd.Parameters.AddWithValue("@ec", (object)errCode ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@em", (object)errMsg ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@tt", (object)tradeType ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ch", (object)channel ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rs", (object)rawSend ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rr", (object)rawRecv ?? DBNull.Value);
                    cn.Open(); cmd.ExecuteNonQuery();
                }
            }
            catch { }
        }

        public static RechargeLogInfo GetLog(string outTradeNo)
        {
            try
            {
                using (var cn = new SqlConnection(Cs))
                using (var cmd = new SqlCommand(
                    "SELECT TOP(1) Person_ID,Total_Fee,Status FROM WX_RechargeLog WHERE Out_Trade_No=@o ORDER BY ID_KEY DESC", cn))
                {
                    cmd.Parameters.AddWithValue("@o", outTradeNo ?? "");
                    cn.Open();
                    using (var rd = cmd.ExecuteReader())
                    {
                        if (rd.Read())
                            return new RechargeLogInfo
                            {
                                PersonId = rd.IsDBNull(0) ? (int?)null : rd.GetInt32(0),
                                Fund = rd.IsDBNull(1) ? (decimal?)null : rd.GetDecimal(1),
                                Status = rd.IsDBNull(2) ? "" : rd.GetString(2)
                            };
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>今日已入账的微信充值金额（单日限额校验用）</summary>
        public static decimal GetTodayRecharged(int personId)
        {
            try
            {
                using (var db = new PsnMgrEntities())
                {
                    return db.Database.SqlQuery<decimal>(
                        "SELECT ISNULL(SUM(Supply_Fund),0) FROM ST_SupplyFund " +
                        "WHERE Person_ID = @p0 AND MOC_No = 'WX' AND Supply_Date >= CONVERT(date, GETDATE())",
                        personId).FirstOrDefault();
                }
            }
            catch
            {
                // 统计失败不阻断充值，只跳过单日限额校验
                return 0m;
            }
        }
    }

    public class JOCat
    {

        /// <summary>
        /// 十六进制卡号转化为整数
        /// </summary>
        /// <param name="hex"></param>
        /// <returns></returns>
        public static uint fnTranCardNo(string hex, bool istran = false)
        {
            if (istran)
                return Convert.ToUInt32(hex, 16);
            else
                return Convert.ToUInt32(hex);
        }

        /// <summary>
        /// 卡号转化16进制
        /// </summary>
        /// <param name="cardno"></param>
        /// <returns></returns>
        public static string fnTranCardNoToHex(uint cardno)
        {
            return cardno.ToString("X8");
        }

        /// <summary>
        /// CRC16校验
        /// </summary>
        /// <param name="strinput"></param>
        /// <returns></returns>
        public static string crc_to_16(string strinput)
        {
            ushort crc = 0xffff;
            ushort x;
            byte[] data = Getbytefromhexstring(strinput);
            for (int i = 0; i < data.Length; i++)
            {
                crc ^= (ushort)(data[i]);
                for (int j = 0; j < 8; j++)
                {
                    if ((crc & 0x0001) != 0)
                    {
                        crc >>= 1;
                        crc ^= 0xA001;
                    }
                    else
                    {
                        crc >>= 1;
                    }
                }
            }
            //高低字节交换
            //x = (byte)(crc >> 8); 
            //crc = (ushort)(crc << 8);
            //crc = (ushort)(crc + x);

            return crc.ToString("X4");  // X4 表示将整型数值输出成4位16进制形式的大写字符
        }

        public static Byte[] Getbytefromhexstring(string strinput)
        {
            Byte[] bytearoutput = new byte[] { };
            if (!string.IsNullOrEmpty(strinput) && strinput.Length % 2 == 0)
            {
                SoapHexBinary hexBinary = null;
                try
                {
                    hexBinary = SoapHexBinary.Parse(strinput);
                    if (hexBinary != null)
                    {
                        bytearoutput = hexBinary.Value;
                    }
                }
                catch (Exception ex)
                {

                }
            }

            return bytearoutput;
        }

        /// <summary>
        /// 生成二维码字符串
        /// </summary>
        /// <param name="cardno"></param>
        /// <param name="bgntime"></param>
        /// <param name="dateTime"></param>
        /// <returns></returns>
        public static string qrcode(uint cardno, DateTime bgntime, DateTime endtime)
        {
            string rlt = "";
            try
            {
                string hex_cardno = fnTranCardNoToHex(cardno);
                string src = hex_cardno + bgntime.ToString("yyyyMMddHHmmss") + endtime.ToString("yyyyMMddHHmmss");
                string crc = crc_to_16(src).ToLower();
                rlt = src + crc;
            }
            catch (Exception ex)
            {
            }
            return rlt;
        }

        /// <summary>
        /// 解析二维码
        /// </summary>
        /// <returns></returns>
        public static bool de_qrcode(string qrcode, ref uint cardno, ref DateTime bgntime, ref DateTime endtime, ref string msg)
        {
            bool rlt = false;
            try
            {
                if (qrcode.Length < (8 + 14 + 14 + 4))
                {
                    msg = "无效二维码,长度不够";
                    return rlt;
                }

                string hex_cardno = qrcode.Substring(0, 8);
                cardno = fnTranCardNo(hex_cardno, true);

                string s_bgntime = qrcode.Substring(8, 14);
                bgntime = DateTime.ParseExact(s_bgntime, "yyyyMMddHHmmss", System.Globalization.CultureInfo.CurrentCulture);
                string s_endtime = qrcode.Substring(22, 14);
                endtime = DateTime.ParseExact(s_endtime, "yyyyMMddHHmmss", System.Globalization.CultureInfo.CurrentCulture);
                string chk_crc = qrcode.Substring(36, 4).ToLower();

                string crc = crc_to_16(qrcode.Substring(0, 36)).ToLower();
                if (chk_crc.Equals(crc) == false)
                {
                    msg = "无效二维码,crc校验码错误";
                    return rlt;
                }
                rlt = true;
            }
            catch (Exception ex)
            {
                msg = "无效二维码," + ex.Message;
            }
            return rlt;
        }
    }
}

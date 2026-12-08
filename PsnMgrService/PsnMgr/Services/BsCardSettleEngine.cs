using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;

namespace PsnMgr.Bs
{
    /// <summary>
    /// 财务结算预演引擎：与 NetCore 版 CardSettleEngine 同一套九段口径（复用 CS uFinancialSettle），
    /// 这里只做「只统计不写库」的预演，执行仍走 BsMaintenanceController.Settle。
    ///
    /// 口径说明（与 NetCore 版逐条对齐，避免两套后端算出不同数字）：
    /// 1) S1 售饭消费按 System_No = 'SF' 归类，列名 EM_ConsumeFund 是 CS 的历史命名，不按列名取 EM；
    /// 2) S2 是其它子系统消费（System_No &lt;&gt; 'SF'）；
    /// 3) S9 为覆盖写对齐，预演时只统计卡片余额合计与人数，供财务判断差额。
    /// </summary>
    public static class BsCardSettleEngine
    {
        /// <summary>一段结算的预演结果。</summary>
        public sealed class Segment
        {
            public string code { get; set; }
            public string name { get; set; }
            public string sourceTable { get; set; }
            public string targetColumn { get; set; }
            public int persons { get; set; }
            public decimal amount { get; set; }
            public string note { get; set; }
        }

        /// <summary>九段定义：段名、来源表、日期字段、金额字段与写入列。</summary>
        public sealed class SegmentDef
        {
            public string code { get; set; }
            public string name { get; set; }
            public string table { get; set; }
            public string dateField { get; set; }
            public string amountExpr { get; set; }
            public string target { get; set; }
            public string note { get; set; }
        }

        public static List<SegmentDef> Definitions()
        {
            return new List<SegmentDef>
            {
                new SegmentDef
                {
                    code = "S1", name = "售饭消费", table = "dbo.XF_Consume", dateField = "Consume_Time",
                    amountExpr = "Consume_Fund", target = "EM_ConsumeFund",
                    note = "System_No = 'SF'；列名 EM_ConsumeFund 为历史命名"
                },
                new SegmentDef
                {
                    code = "S2", name = "其它子系统消费", table = "dbo.XF_Consume", dateField = "Consume_Time",
                    amountExpr = "Consume_Fund", target = "XF_ConsumeFund", note = "System_No <> 'SF'"
                },
                new SegmentDef
                {
                    code = "S3", name = "充值存款", table = "dbo.ST_SupplyFund", dateField = "Supply_Date",
                    amountExpr = "Supply_Fund", target = "Supply_Fund", note = ""
                },
                new SegmentDef
                {
                    code = "S4", name = "个人取款", table = "dbo.ST_TakeFund", dateField = "Take_Date",
                    amountExpr = "Take_Fund", target = "Take_Fund", note = ""
                },
                new SegmentDef
                {
                    code = "S5", name = "销户退款", table = "dbo.ST_DeleteCard", dateField = "Del_Date",
                    amountExpr = "Back_Fund", target = "Back_Fund",
                    note = "同时累加 Back_SmallFund 与 Back_Foregift"
                },
                new SegmentDef
                {
                    code = "S6", name = "补贴发放", table = "dbo.ST_Subsidy", dateField = "Subsidy_Date",
                    amountExpr = "Subsidy_Fund", target = "Subsidy_Fund", note = ""
                },
                new SegmentDef
                {
                    code = "S7", name = "换卡补卡工费", table = "dbo.ST_AlterCard", dateField = "Alter_Date",
                    amountExpr = "Alter_Fee", target = "AlterCard_Fund", note = ""
                },
                new SegmentDef
                {
                    code = "S8", name = "小金额转账", table = "dbo.ST_TransferAccount", dateField = "Transfer_Date",
                    amountExpr = "Transfer_Fund", target = "Transfer_Fund", note = ""
                },
                new SegmentDef
                {
                    code = "S9", name = "账户余额对齐", table = "dbo.ST_Card", dateField = "",
                    amountExpr = "Card_Balance", target = "Account_Balance",
                    note = "覆盖写，非累加；差额非 0 说明期间存在未纳入的流水类型"
                }
            };
        }

        /// <summary>结算日边界：CS 用「结算日 23:59:59」作为闭区间上限。</summary>
        public static DateTime EndOfDay(DateTime settleDate)
        {
            return settleDate.Date.AddDays(1).AddSeconds(-1);
        }

        /// <summary>
        /// 预演：只统计不写库。返回九段的人数与金额合计，以及余额对齐差额与待建档人数。
        /// </summary>
        public static List<Segment> Preview(SqlSession db, DateTime settleDate, out decimal balanceGap, out int missingAccounts)
        {
            var end = EndOfDay(settleDate);
            var list = new List<Segment>();

            foreach (var def in Definitions())
            {
                var segment = new Segment
                {
                    code = def.code,
                    name = def.name,
                    sourceTable = def.table,
                    targetColumn = def.target,
                    note = def.note
                };

                if (def.code == "S9")
                {
                    var row = db.QuerySingleRow(
                        "SELECT COUNT(1) AS Persons, ISNULL(SUM(Card_Balance), 0) AS Amount FROM dbo.ST_Card WHERE Person_ID > 0");
                    segment.persons = ReportUtil.Int(ReportUtil.Val(row, "Persons"));
                    segment.amount = ReportUtil.Money(ReportUtil.Val(row, "Amount"));
                }
                else
                {
                    var where = " WHERE [" + def.dateField + "] <= @end";
                    if (def.code == "S1") where += " AND System_No = N'SF'";
                    else if (def.code == "S2") where += " AND System_No <> N'SF'";

                    var sql = "SELECT COUNT(DISTINCT Person_ID) AS Persons, ISNULL(SUM(" + def.amountExpr + "), 0) AS Amount"
                              + " FROM " + def.table + where;
                    var row = db.QuerySingleRow(sql, SqlSession.P("@end", end));
                    segment.persons = ReportUtil.Int(ReportUtil.Val(row, "Persons"));
                    segment.amount = ReportUtil.Money(ReportUtil.Val(row, "Amount"));
                }

                list.Add(segment);
            }

            // 对齐差额：卡片余额合计 - 已记账余额合计
            var cardSum = ReportUtil.Money(db.Scalar("SELECT ISNULL(SUM(Card_Balance), 0) FROM dbo.ST_Card WHERE Person_ID > 0"));
            var accountSum = ReportUtil.Money(db.Scalar("SELECT ISNULL(SUM(Account_Balance), 0) FROM dbo.ST_PersonAccount"));
            balanceGap = cardSum - accountSum;

            // 待建档人数：结算前必须先补齐，否则后续 UPDATE 会漏人
            missingAccounts = db.ScalarInt(
                "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_ID NOT IN (SELECT Person_ID FROM dbo.ST_PersonAccount)");

            return list;
        }

        /// <summary>结算日文本（yyyy-MM-dd），确认码取其紧凑形式 yyyyMMdd。</summary>
        public static string DateText(DateTime date)
        {
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}

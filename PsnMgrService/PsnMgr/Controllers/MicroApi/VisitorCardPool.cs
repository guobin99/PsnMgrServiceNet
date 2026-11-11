using PsnMgr.Models;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;

namespace PsnMgr.Controllers.Api
{
    /// <summary>
    /// 访客临时卡池：从现场预置的闲置卡里分配/释放，并同步门禁授权。
    ///   分配：WX_VisitorCard 占一张 → MJ_Person.Acs_Card 绑卡 → 写 MJ_PsnDoorRight 授权
    ///   释放：删该人员槽位上的访客授权 → 清空 Acs_Card → 卡片回池
    /// 门点来自 ST_SysParam.'VIS.DoorRights'（如 "01-1,01-2"）；未配置则只分配卡号不授权。
    /// 卡池为空时不阻断审批，调用方降级为只发二维码凭证。
    /// </summary>
    public static class VisitorCardPool
    {
        /// <summary>
        /// 分配临时卡并授权门禁。
        ///   preferredCardNo 为空 → 按卡号顺序自动取第一张空闲卡；
        ///   指定卡号 → 只尝试那一张（现场发卡时由前台指定）。
        /// 返回卡号；无可用卡返回 null 并给出原因。
        /// </summary>
        public static string Allocate(PsnMgrEntities db, string applyNo, string preferredCardNo, out string msg)
        {
            msg = "";
            string want = (preferredCardNo ?? "").Trim();

            CardRow card;
            if (want.Length > 0)
            {
                card = db.Database.SqlQuery<CardRow>(
                    "SELECT Card_No, Mj_Person_ID FROM WX_VisitorCard WHERE Card_No = @p0 AND State = 0",
                    new SqlParameter("@p0", want)).FirstOrDefault();
                if (card == null) { msg = "指定的临时卡不存在或已被占用（" + want + "）"; return null; }
            }
            else
            {
                card = db.Database.SqlQuery<CardRow>(
                    "SELECT TOP 1 Card_No, Mj_Person_ID FROM WX_VisitorCard WHERE State = 0 ORDER BY Card_No")
                    .FirstOrDefault();
                if (card == null) { msg = "临时卡池已用尽"; return null; }
            }

            // State 做乐观锁，避免两人同时抢到同一张卡
            int affected = db.Database.ExecuteSqlCommand(
                @"UPDATE WX_VisitorCard
                  SET State = 1, Apply_No = @p0, Bind_Time = GETDATE(), Release_Time = NULL
                  WHERE Card_No = @p1 AND State = 0",
                new SqlParameter("@p0", applyNo),
                new SqlParameter("@p1", card.Card_No));
            if (affected == 0) { msg = "临时卡已被占用，请重试"; return null; }

            // 门禁按人员授权，卡只是凭据 → 先把卡号绑到固定人员槽位
            db.Database.ExecuteSqlCommand(
                "UPDATE MJ_Person SET Acs_Card = @p0, Update_Date = GETDATE() WHERE Person_ID = @p1",
                new SqlParameter("@p0", card.Card_No),
                new SqlParameter("@p1", card.Mj_Person_ID));

            var doors = DoorRights(db);
            if (doors.Count == 0)
            {
                msg = "未配置访客授权门点（ST_SysParam: VIS.DoorRights），卡已分配但不能开门";
                return card.Card_No;
            }

            foreach (var d in doors) GrantDoor(db, card.Mj_Person_ID, d.CtrlNo, d.DoorNo);
            return card.Card_No;
        }

        /// <summary>不指定卡号的分配（自动挑第一张空闲卡）</summary>
        public static string Allocate(PsnMgrEntities db, string applyNo, out string msg)
        {
            return Allocate(db, applyNo, null, out msg);
        }

        /// <summary>空闲卡列表（供审批/发卡时选择）</summary>
        public static List<CardRow> FreeCards(PsnMgrEntities db)
        {
            return db.Database.SqlQuery<CardRow>(
                @"SELECT Card_No, Mj_Person_ID, ISNULL(Remark,'') AS Remark
                  FROM WX_VisitorCard WHERE State = 0 ORDER BY Card_No").ToList();
        }

        /// <summary>释放该申请单占用的临时卡（删授权 + 解绑 + 回池）；没有卡也不报错</summary>
        public static void Release(PsnMgrEntities db, string applyNo)
        {
            if (string.IsNullOrEmpty(applyNo)) return;

            var cards = db.Database.SqlQuery<CardRow>(
                "SELECT Card_No, Mj_Person_ID FROM WX_VisitorCard WHERE Apply_No = @p0 AND State = 1",
                new SqlParameter("@p0", applyNo)).ToList();

            var doors = DoorRights(db);
            foreach (var c in cards)
            {
                foreach (var d in doors) RevokeDoor(db, c.Mj_Person_ID, d.CtrlNo, d.DoorNo);
                db.Database.ExecuteSqlCommand(
                    "UPDATE MJ_Person SET Acs_Card = NULL, Update_Date = GETDATE() WHERE Person_ID = @p0",
                    new SqlParameter("@p0", c.Mj_Person_ID));
                db.Database.ExecuteSqlCommand(
                    "UPDATE WX_VisitorCard SET State = 0, Apply_No = NULL, Release_Time = GETDATE() WHERE Card_No = @p0",
                    new SqlParameter("@p0", c.Card_No));
            }
        }

        /// <summary>卡池可分配数量（0 表示用尽，可提示管理员补卡）</summary>
        public static int FreeCount(PsnMgrEntities db)
        {
            return db.Database.SqlQuery<int>("SELECT COUNT(1) FROM WX_VisitorCard WHERE State = 0").FirstOrDefault();
        }

        // ================= 内部 =================
        private static void GrantDoor(PsnMgrEntities db, int personId, string ctrlNo, int doorNo)
        {
            db.Database.ExecuteSqlCommand(
                @"IF NOT EXISTS (SELECT 1 FROM MJ_PsnDoorRight
                                 WHERE Person_ID = @p0 AND Ctrl_No = @p1 AND Door_No = @p2)
                  INSERT INTO MJ_PsnDoorRight (Person_ID, Ctrl_No, Door_No, PsnTime_No, FirstCardOpen)
                  VALUES (@p0, @p1, @p2, NULL, 0)",
                new SqlParameter("@p0", personId),
                new SqlParameter("@p1", ctrlNo),
                new SqlParameter("@p2", doorNo));
        }

        private static void RevokeDoor(PsnMgrEntities db, int personId, string ctrlNo, int doorNo)
        {
            db.Database.ExecuteSqlCommand(
                "DELETE FROM MJ_PsnDoorRight WHERE Person_ID = @p0 AND Ctrl_No = @p1 AND Door_No = @p2",
                new SqlParameter("@p0", personId),
                new SqlParameter("@p1", ctrlNo),
                new SqlParameter("@p2", doorNo));
        }

        /// <summary>解析 ST_SysParam.'VIS.DoorRights'：'01-1,01-2' → 门点列表</summary>
        private static List<DoorRef> DoorRights(PsnMgrEntities db)
        {
            var list = new List<DoorRef>();
            string value = db.Database.SqlQuery<string>(
                "SELECT Param_Value FROM ST_SysParam WHERE Param_Code = 'VIS.DoorRights'").FirstOrDefault();
            if (string.IsNullOrEmpty(value)) return list;

            foreach (string item in value.Split(new[] { ',', '，', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = item.Trim().Split('-');
                if (parts.Length != 2) continue;
                int doorNo;
                string ctrlNo = parts[0].Trim();
                if (ctrlNo.Length == 0 || !int.TryParse(parts[1].Trim(), out doorNo)) continue;
                list.Add(new DoorRef { CtrlNo = ctrlNo, DoorNo = doorNo });
            }
            return list;
        }

        public class CardRow
        {
            public string Card_No { get; set; }
            public int Mj_Person_ID { get; set; }
            public string Remark { get; set; }
        }

        public class DoorRef
        {
            public string CtrlNo { get; set; }
            public int DoorNo { get; set; }
        }
    }
}

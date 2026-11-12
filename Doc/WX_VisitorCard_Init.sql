/* ===================================================================
   访客临时卡 —— 取卡口径与自检脚本（SQL Server）
   -------------------------------------------------------------------
   自 2026-11-12 起，访客卡不再维护独立卡池表，直接使用一卡通里已有的
   「访客卡」，口径如下：

     ST_CardType.type_sign = 'FK'          -- 访客卡类型（Type_No=2/6 都算）
     ST_Card.Type_No       = ST_CardType.Type_No
     ST_Card.Person_ID     = ST_Person.Person_ID
     卡号                   = ST_Person.Card_No

   可用性（代码 VisitorCardPool.FreeSql 与此一致）：
     · 卡正常 Card_State = 0
     · 人员未删除 Is_Del = 0
     · 没被未结束的访客单占用：
         VisitorApply.Empower_Card_No = 卡号
         且 VisitOrNot IN (0,1)        -- 待审批也可能已被厂商预占
         且 check_outtime IS NULL
         且 End_Date >= 现在

   生命周期：
     分配 → ST_Card.Card_ValidDate 延长到本次拜访的 End_Date（过期卡因此被复用）
     签离/作废 → Card_ValidDate = 现在（立即作废，不保留原有效期）

   注意：不再写 MJ_Person.Acs_Card / MJ_PsnDoorRight
     · MJ_Person.Acs_Card 是多卡号换行分隔字段，覆盖写会冲掉原有卡号
     · 访客人员的门禁授权是常驻的，无需每次增删
     · ST_SysParam.'VIS.DoorRights' 因此已废弃，保留不影响运行
   =================================================================== */

-- USE [PsnMgr];  -- ← 按实际数据库名修改
-- GO

/* ---------- 1. 列出全部访客卡及可用状态 ---------- */
SELECT p.Card_No              AS 卡号,
       p.Person_Name          AS 绑定人员,
       p.Person_No            AS 人员编号,
       c.Type_No              AS 卡类型,
       t.Type_Name            AS 类型名称,
       c.Card_State           AS 卡状态,          -- 0 正常
       c.Card_ValidDate       AS 卡有效期,
       CASE WHEN EXISTS (
            SELECT 1 FROM VisitorApply v
            WHERE v.Empower_Card_No = p.Card_No
              AND v.VisitOrNot IN (0, 1)
              AND v.check_outtime IS NULL
              AND v.End_Date >= GETDATE()) THEN N'占用中' ELSE N'可用' END AS 当前状态
FROM ST_Card c
JOIN ST_CardType t ON t.Type_No = c.Type_No
JOIN ST_Person p   ON p.Person_ID = c.Person_ID
WHERE t.type_sign = 'FK'
ORDER BY p.Card_No;
GO

/* ---------- 2. 只列可分配（与代码口径一致） ---------- */
SELECT p.Card_No AS 卡号, p.Person_Name AS 绑定人员, c.Card_ValidDate AS 卡有效期
FROM ST_Card c
JOIN ST_CardType t ON t.Type_No = c.Type_No
JOIN ST_Person p   ON p.Person_ID = c.Person_ID
WHERE t.type_sign = 'FK'
  AND ISNULL(c.Card_State, 0) = 0
  AND p.Is_Del = 0
  AND p.Card_No IS NOT NULL AND p.Card_No <> ''
  AND NOT EXISTS (
      SELECT 1 FROM VisitorApply v
      WHERE v.Empower_Card_No = p.Card_No
        AND v.VisitOrNot IN (0, 1)
        AND v.check_outtime IS NULL
        AND v.End_Date >= GETDATE())
ORDER BY p.Card_No;
GO

/* ---------- 3. 卡不够用怎么办 ----------
   不要直接 INSERT ST_Card（涉及余额/单位/权限/IC 同步，容易造出脏卡）。
   请在一卡通系统里「给访客人员发卡」，卡类型选 type_sign='FK' 的访客卡；
   发完用上面第 2 段脚本复查即可。
   若访客人员在 ST_Person 里没有 Card_No，说明卡号没回写，需在该系统重新绑定。
*/

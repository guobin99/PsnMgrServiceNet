/* ===================================================================
   访客临时卡池 + 门禁授权参数 — SQL Server
   -------------------------------------------------------------------
   背景：访客通行凭证要"临时卡 + 二维码"双轨。
     临时卡：从现场预置的闲置卡池里分配，审批通过时把卡号绑到门禁人员槽位，
             并写入 MJ_PsnDoorRight 授权；签离时释放（删授权 + 解绑卡号）。
     二维码：后端签发带签名的 token，前台/门点扫码调 /api/m/visitor/verify 核验。
   -------------------------------------------------------------------
   设计要点：
     1) 门禁按「人员」授权（MJ_PsnDoorRight.Person_ID），所以每张访客卡都要
        预先对应一个固定的门禁人员槽位（Mj_Person_ID），不能一卡多人混用。
     2) 卡池全部占用时审批不失败——降级为只发二维码凭证，并提示管理员补卡。
     3) 卡池表是新表，不改 VisitorApply 结构（按现场要求）。
   =================================================================== */

-- USE [PsnMgr];  -- ← 按实际数据库名修改
-- GO

/* ---------- 1. 访客临时卡池 ---------- */
IF OBJECT_ID(N'dbo.WX_VisitorCard', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_VisitorCard
    (
        Card_No        varchar(12)  NOT NULL,          -- 临时卡号（写入 MJ_Person.Acs_Card）
        Mj_Person_ID   int          NOT NULL,          -- 该卡对应的门禁人员槽位（MJ_Person.Person_ID）
        State          tinyint      NOT NULL CONSTRAINT DF_WX_VisitorCard_State DEFAULT(0),
                                                       -- 0=空闲 1=占用 2=停用
        Apply_No       varchar(50)  NULL,              -- 当前占用的访客申请单
        Bind_Time      datetime     NULL,
        Release_Time   datetime     NULL,
        Remark         nvarchar(100) NULL,
        CONSTRAINT PK_WX_VisitorCard PRIMARY KEY CLUSTERED (Card_No)
    );

    CREATE INDEX IX_WX_VisitorCard_State ON dbo.WX_VisitorCard (State, Card_No);
END
GO

/* ---------- 2. 访客授权门点（ST_SysParam） ----------
   Param_Value 格式："控制器编号-门编号,控制器编号-门编号"
   例：01-1,01-2 表示控制器 01 的 1 号门、2 号门。
   未配置时：审批只分配卡号、不写门禁授权（卡刷不开门），并在返回里提示。            */
IF NOT EXISTS (SELECT 1 FROM dbo.ST_SysParam WHERE Param_Code = 'VIS.DoorRights')
BEGIN
    INSERT INTO dbo.ST_SysParam (Param_Code, Param_Name, Param_Value)
    VALUES ('VIS.DoorRights', N'访客授权门点（控制器-门，逗号分隔）', N'');
END
GO

/* ---------- 3. 现场登记卡池（示例，按实际卡号/人员槽位修改后执行） ----------
   Mj_Person_ID 必须是 MJ_Person 里专供访客卡使用的固定人员，不能复用员工。
   建议先在 MJ_Person 建 N 个「访客卡槽」人员（User_No 如 VISITOR01..N），再登记到这里。

INSERT INTO dbo.WX_VisitorCard (Card_No, Mj_Person_ID, State, Remark)
VALUES ('10000001', 20001, 0, N'访客卡1号'),
       ('10000002', 20002, 0, N'访客卡2号'),
       ('10000003', 20003, 0, N'访客卡3号');
*/

/* ---------- 4. 校验 ---------- */
SELECT (SELECT COUNT(1) FROM dbo.WX_VisitorCard)                AS CardTotal,
       (SELECT COUNT(1) FROM dbo.WX_VisitorCard WHERE State=0)  AS CardFree,
       (SELECT Param_Value FROM dbo.ST_SysParam WHERE Param_Code='VIS.DoorRights') AS DoorRights;
GO

/* ===================================================================
   考勤申请（审批）表初始化脚本 — SQL Server
   -------------------------------------------------------------------
   背景：补签 / 请假原先直接写厂商表 KQ_SupplyTime、KQ_Leave，等于“提交即生效”，
         没有审批环节；申诉写 WX_KQ_Appeal 后无人审批，也从不回写考勤。
         现改为「审批表 + 厂商表」分离：
           提交  → 只写 WX_KQ_Apply（Status=0 待审批）
           审批  → 通过才写 KQ_SupplyTime / KQ_Leave，并触发 KQ_pd_CalcDaily 重算
                 → 驳回只改状态，不碰厂商表
   -------------------------------------------------------------------
   表：WX_KQ_Apply
     Status        0=待审批 1=已通过 2=已驳回 3=已撤回
     Apply_Type    resign=补签 / leave=请假 / appeal=申诉
     Target_Table  审批通过后写入的厂商表名（KQ_SupplyTime / KQ_Leave）
     Target_Ids    写入厂商表后的主键（多天请假用逗号分隔），便于追查与撤销
   注意：
     1) KQ_SupplyTimeHistory 按现场要求「保持单写」，本方案不写历史表。
     2) 中文列统一 nvarchar，与 WX_Message / WX_Feedback 一致。
   =================================================================== */

-- USE [PsnMgr];  -- ← 按实际数据库名修改
-- GO

IF OBJECT_ID(N'dbo.WX_KQ_Apply', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_KQ_Apply
    (
        ID_KEY        bigint         IDENTITY(1,1) NOT NULL,
        Apply_No      varchar(30)    NOT NULL,          -- 申请号：KQ + yyyyMMddHHmmss + 3位随机
        Person_ID     int            NOT NULL,
        Person_No     varchar(30)    NULL,
        Person_Name   nvarchar(50)   NULL,
        Apply_Type    varchar(10)    NOT NULL,          -- resign / leave / appeal

        -- 补签
        Supply_Date   varchar(10)    NULL,              -- yyyy-MM-dd
        Supply_Time   varchar(5)     NULL,              -- HH:mm
        Supply_Class  smallint       NULL,              -- 1=上班 2=下班

        -- 请假（允许跨天，首尾保留时间）
        Kind_No       varchar(4)     NULL,
        Kind_Name     nvarchar(20)   NULL,
        Leave_Bgn     varchar(20)    NULL,              -- yyyy-MM-dd HH:mm
        Leave_End     varchar(20)    NULL,              -- yyyy-MM-dd HH:mm
        Leave_Hour    float          NULL,              -- 自然小时数（合计）
        Leave_Days    int            NULL,              -- 覆盖天数

        -- 申诉
        Appeal_Date   varchar(10)    NULL,
        Appeal_Type   nvarchar(20)   NULL,              -- 迟到误判 / 早退误判 / 缺卡异常
        Appeal_Time   varchar(5)     NULL,              -- 应为的打卡时刻（回写补签用）

        Reason        nvarchar(200)  NULL,
        Status        tinyint        NOT NULL CONSTRAINT DF_WX_KQ_Apply_Status DEFAULT(0),
        Audit_User    nvarchar(50)   NULL,
        Audit_Time    datetime       NULL,
        Audit_Remark  nvarchar(200)  NULL,
        Target_Table  varchar(20)    NULL,
        Target_Ids    nvarchar(400)  NULL,
        Source        varchar(10)    NULL,              -- h5 / mp / legacy
        Create_Time   datetime       NOT NULL CONSTRAINT DF_WX_KQ_Apply_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_KQ_Apply PRIMARY KEY CLUSTERED (ID_KEY)
    );

    CREATE UNIQUE INDEX UX_WX_KQ_Apply_No ON dbo.WX_KQ_Apply (Apply_No);
    CREATE INDEX IX_WX_KQ_Apply_Person ON dbo.WX_KQ_Apply (Person_ID, Create_Time DESC);
    CREATE INDEX IX_WX_KQ_Apply_Audit ON dbo.WX_KQ_Apply (Status, Apply_Type, Create_Time DESC);
END
GO

/* -------------------------------------------------------------------
   可选：把旧的 WX_KQ_Appeal 记录并入新表（幂等，可重复执行）
   注意：旧申诉当年「审批通过」也从未回写考勤，这里会把审核备注标注清楚，
        管理员需要人工确认是否要补写补签记录。
   ------------------------------------------------------------------- */
IF OBJECT_ID(N'dbo.WX_KQ_Appeal', N'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.WX_KQ_Apply
        (Apply_No, Person_ID, Apply_Type, Appeal_Date, Appeal_Type, Reason,
         Status, Audit_Time, Audit_Remark, Source, Create_Time)
    SELECT 'LA' + CAST(a.ID_KEY AS varchar(20)), a.Person_ID, 'appeal', a.Appeal_Date, a.Appeal_Type, a.Reason,
           CASE a.Status WHEN 'approved' THEN 1 WHEN 'rejected' THEN 2 ELSE 0 END,
           a.Update_Time, N'历史申诉数据（当年未回写考勤，如需补请人工处理）', 'legacy',
           ISNULL(a.Create_Time, GETDATE())
    FROM dbo.WX_KQ_Appeal a
    WHERE NOT EXISTS (SELECT 1 FROM dbo.WX_KQ_Apply x WHERE x.Apply_No = 'LA' + CAST(a.ID_KEY AS varchar(20)));
END
GO

/* 校验 */
SELECT OBJECT_NAME(OBJECT_ID(N'dbo.WX_KQ_Apply')) AS ApplyTable;

SELECT Status, Apply_Type, COUNT(1) AS Cnt
FROM dbo.WX_KQ_Apply
GROUP BY Status, Apply_Type
ORDER BY Status, Apply_Type;
GO

/* ===================================================================
   意见反馈（工单）表初始化脚本 — SQL Server
   -------------------------------------------------------------------
   现状：H5 / 小程序的「意见反馈」原先只在页面里 setTimeout 造了个工单号，
         既不落库也不上传图片，关闭页面即丢失。
   本脚本建立两张表，让反馈真正进后台：
     WX_Feedback       工单主表（一条反馈一行）
     WX_FeedbackImage  图片子表（一条反馈最多 3 张，varbinary 存原图）
   关联：WX_Feedback.Person_ID → ST_Person.Person_ID
         WX_FeedbackImage.Ticket_No → WX_Feedback.Ticket_No
   字符集：中文列统一用 nvarchar（与 WX_Message 一致），避免依赖库排序规则。
   可重复执行：表/索引均先判存在再建。
   =================================================================== */

-- USE [PsnMgr];  -- ← 按实际数据库名修改
-- GO

/* ---------- 1. 工单主表 ---------- */
IF OBJECT_ID(N'dbo.WX_Feedback', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_Feedback
    (
        ID_KEY        bigint        IDENTITY(1,1) NOT NULL,
        Ticket_No     varchar(30)   NOT NULL,          -- 工单号：GD + yyyyMMddHHmmss + 3位随机
        Person_ID     int           NOT NULL,          -- 提交人（取自登录 token）
        Person_No     varchar(30)   NULL,              -- 工号快照，便于后台按工号检索
        Person_Name   nvarchar(50)  NULL,              -- 姓名快照
        Card_No       varchar(30)   NULL,              -- 卡号快照
        Feed_Type     nvarchar(20)  NOT NULL,          -- 反馈类型：消费/门禁/订餐/访客/考勤/其他问题
        Content       nvarchar(1000) NOT NULL,         -- 问题描述（最短 10 字，服务端校验）
        Contact       nvarchar(100) NOT NULL,          -- 联系方式（手机号/邮箱）
        Image_Count   int           NOT NULL CONSTRAINT DF_WX_Feedback_Image_Count DEFAULT(0),
        Status        tinyint       NOT NULL CONSTRAINT DF_WX_Feedback_Status DEFAULT(0),
                                                       -- 0=待处理 1=处理中 2=已回复 3=已关闭
        Reply_Content nvarchar(1000) NULL,             -- 处理回复
        Reply_User    nvarchar(50)  NULL,              -- 处理人
        Reply_Time    datetime      NULL,
        Source        varchar(10)   NULL,              -- 来源：h5 / mp
        Create_Time   datetime      NOT NULL CONSTRAINT DF_WX_Feedback_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_Feedback PRIMARY KEY CLUSTERED (ID_KEY)
    );

    CREATE UNIQUE INDEX UX_WX_Feedback_TicketNo ON dbo.WX_Feedback (Ticket_No);
    CREATE INDEX IX_WX_Feedback_Person ON dbo.WX_Feedback (Person_ID, Create_Time DESC);
    CREATE INDEX IX_WX_Feedback_Status ON dbo.WX_Feedback (Status, Create_Time DESC);
END
GO

/* ---------- 2. 图片子表 ---------- */
IF OBJECT_ID(N'dbo.WX_FeedbackImage', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WX_FeedbackImage
    (
        ID_KEY       bigint         IDENTITY(1,1) NOT NULL,
        Ticket_No    varchar(30)    NOT NULL,
        Seq          int            NOT NULL,           -- 第几张，从 1 开始
        Content_Type varchar(30)    NULL,               -- image/jpeg、image/png
        Photo        varbinary(max) NOT NULL,
        Create_Time  datetime       NOT NULL CONSTRAINT DF_WX_FeedbackImage_Create_Time DEFAULT(GETDATE()),
        CONSTRAINT PK_WX_FeedbackImage PRIMARY KEY CLUSTERED (ID_KEY)
    );

    CREATE INDEX IX_WX_FeedbackImage_Ticket ON dbo.WX_FeedbackImage (Ticket_No, Seq);
END
GO

/* ---------- 3. 校验 ---------- */
SELECT OBJECT_NAME(OBJECT_ID(N'dbo.WX_Feedback')) AS FeedbackTable,
       OBJECT_NAME(OBJECT_ID(N'dbo.WX_FeedbackImage')) AS ImageTable;

SELECT TOP 5 Ticket_No, Person_Name, Feed_Type, Status, Create_Time
FROM dbo.WX_Feedback
ORDER BY Create_Time DESC;
GO

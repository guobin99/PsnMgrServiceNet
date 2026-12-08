using System;
using System.Collections.Generic;
using System.Net;
using System.Web.Http;
using PsnMgr.Bs;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 组织树：操作员管理、部门数据权限、黑名单部门筛选的公共上下文。
    /// 与 NetCore 版 DepartmentsController 同名同契约（api/system/departments/tree）。
    /// 层级以 Dept_No 为准（两位一级），与 BsOrg 的层级算法一致。
    /// </summary>
    [RoutePrefix("api/system/departments")]
    public class BsDepartmentsController : ApiController
    {
        /// <summary>
        /// GET api/system/departments/tree?includeDisabled=false&amp;countMode=active
        /// countMode=active 时补 activeCount（含下级）与 activeDirect（仅本部门）。
        /// </summary>
        [HttpGet]
        [Route("tree")]
        [BsRequire("system:operator:view", "system:deptright:view", "system:blacklist:view",
                   "card:blacklist:view", "system:cashierauth:view")]
        public IHttpActionResult Tree(bool includeDisabled = false, string countMode = null)
        {
            using (var db = SqlAccess.Open())
            {
                var sql = @"SELECT Dept_ID, Dept_No, Dept_Name, Dept_Chief, ISNULL(Dept_Total, 0) AS Dept_Total,
                                   ISNULL(Is_Del, 0) AS Is_Del, BS_Sort_No
                              FROM dbo.ST_Department";
                if (!includeDisabled) sql += " WHERE ISNULL(Is_Del, 0) = 0";
                sql += " ORDER BY Dept_No, Dept_ID";

                var rows = db.QueryRows(sql);

                // 先建 Dept_No -> Dept_ID 索引，父节点按「去掉末两位」推导
                var byNo = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    var no = ReportUtil.Text(ReportUtil.Val(row, "Dept_No")).Trim();
                    if (no.Length == 0 || byNo.ContainsKey(no)) continue;
                    byNo[no] = row;
                }

                var items = new List<DepartmentTreeNodeDto>();
                foreach (var row in rows)
                {
                    var no = ReportUtil.Text(ReportUtil.Val(row, "Dept_No")).Trim();
                    var parentNo = BsOrg.GetParentNo(no);
                    Dictionary<string, object> parent;
                    int? parentId = null;
                    if (parentNo != null && byNo.TryGetValue(parentNo, out parent))
                        parentId = ReportUtil.Int(ReportUtil.Val(parent, "Dept_ID"));

                    items.Add(new DepartmentTreeNodeDto
                    {
                        deptId = ReportUtil.Int(ReportUtil.Val(row, "Dept_ID")),
                        deptNo = no,
                        deptName = ReportUtil.Text(ReportUtil.Val(row, "Dept_Name")),
                        parentId = parentId,
                        level = BsOrg.GetLevel(no),
                        chief = ReportUtil.Text(ReportUtil.Val(row, "Dept_Chief")),
                        personCount = ReportUtil.Int(ReportUtil.Val(row, "Dept_Total")),
                        disabled = ReportUtil.Int(ReportUtil.Val(row, "Is_Del")) != 0,
                        sortNo = ReportUtil.Int(ReportUtil.Val(row, "BS_Sort_No")),
                        activeCount = null,
                        activeDirect = null
                    });
                }

                if (string.Equals(countMode, "active", StringComparison.OrdinalIgnoreCase))
                {
                    // 在册人数（含下级）：按 Dept_No 前缀向下汇总，口径与黑名单部门筛选一致，
                    // 只做只读统计，不回写 ST_Department.Dept_Total。
                    var subtree = db.QueryRows(
                        @"SELECT d.Dept_ID AS deptId, COUNT(p.Person_ID) AS activeCount
                            FROM dbo.ST_Department d
                            LEFT JOIN dbo.ST_Department child
                              ON child.Dept_No = d.Dept_No OR child.Dept_No LIKE d.Dept_No + '%'
                            LEFT JOIN dbo.ST_Person p
                              ON p.Dept_ID = child.Dept_ID AND ISNULL(p.Is_Del, 0) = 0
                           GROUP BY d.Dept_ID");
                    var bySubtree = new Dictionary<int, int>();
                    foreach (var row in subtree)
                        bySubtree[ReportUtil.Int(ReportUtil.Val(row, "deptId"))] = ReportUtil.Int(ReportUtil.Val(row, "activeCount"));

                    // 本部门在册人数（不含下级）
                    var direct = db.QueryRows(
                        @"SELECT p.Dept_ID AS deptId, COUNT(1) AS activeCount
                            FROM dbo.ST_Person p
                           WHERE ISNULL(p.Is_Del, 0) = 0
                           GROUP BY p.Dept_ID");
                    var byDirect = new Dictionary<int, int>();
                    foreach (var row in direct)
                        byDirect[ReportUtil.Int(ReportUtil.Val(row, "deptId"))] = ReportUtil.Int(ReportUtil.Val(row, "activeCount"));

                    foreach (var item in items)
                    {
                        int value;
                        if (bySubtree.TryGetValue(item.deptId, out value)) item.activeCount = value;
                        if (byDirect.TryGetValue(item.deptId, out value)) item.activeDirect = value;
                    }
                }

                return BsApi.Ok(items);
            }
        }
    }

    /// <summary>组织树节点：字段名与前端 DepartmentTreeNode 一一对应。</summary>
    public class DepartmentTreeNodeDto
    {
        public int deptId { get; set; }
        public string deptNo { get; set; }
        public string deptName { get; set; }
        public int? parentId { get; set; }
        public int level { get; set; }
        public string chief { get; set; }
        public int personCount { get; set; }
        public int? activeCount { get; set; }
        public int? activeDirect { get; set; }
        public bool disabled { get; set; }
        public int? sortNo { get; set; }
    }
}

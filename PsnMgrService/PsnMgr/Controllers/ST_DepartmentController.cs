using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Http;
using System.Web.Http.Description;
using log4net;
using PsnMgr.Models;

namespace PsnMgr.Controllers
{
    //[Authorize]
    public class ST_DepartmentController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_Department
        public IQueryable<ST_Department> GetST_Department()
        {
            //var logger = LogManager.GetLogger(this.GetType());            
            //logger.Info("GetST_Department获取所有部门");
            db.Database.ExecuteSqlCommand("update sd set Dept_Total=sp.person_count from ST_Department sd,(select dept_id,count(1) person_count from st_person where is_del=0 group by dept_id) sp where sd.Dept_ID=sp.Dept_ID");
            return db.ST_Department;
        }

        // GET: api/ST_Department/5
        [ResponseType(typeof(ST_Department))]
        public async Task<IHttpActionResult> GetST_Department(int id)
        {
            await db.Database.ExecuteSqlCommandAsync("update sd set Dept_Total=sp.person_count from ST_Department sd,(select dept_id,count(1) person_count from st_person where is_del=0 group by dept_id) sp where sd.Dept_ID=sp.Dept_ID");
            ST_Department sT_Department = await db.ST_Department.FindAsync(id);
            if (sT_Department == null)
            {
                return NotFound();
            }

            return Ok(sT_Department);
        }

        // PUT: api/ST_Department/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_Department(int id, ST_Department sT_Department)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_Department.Dept_ID)
            {
                return BadRequest();
            }

            db.Entry(sT_Department).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_DepartmentExists(id))
                {
                    return NotFound();
                }
                else
                {
                    throw;
                }
            }

            return StatusCode(HttpStatusCode.NoContent);
        }

        // POST: api/ST_Department
        [ResponseType(typeof(ST_Department))]
        public async Task<IHttpActionResult> PostST_Department(ST_Department sT_Department)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            try
            {
                if (sT_Department.Dept_ID <= 0)
                {
                    ST_Identity sT_Identity = await db.ST_Identity.FindAsync("ST_Department");
                    if (sT_Identity == null)
                    {
                        sT_Department.Dept_ID = 1;
                        sT_Identity = new ST_Identity()
                        {
                            Table_Name = "ST_Department",
                            Current_ID = 2,
                        };
                        db.ST_Identity.Add(sT_Identity);
                        //await db.SaveChangesAsync();//保存
                    }
                    else
                    {
                        sT_Department.Dept_ID = sT_Identity.Current_ID;
                        sT_Identity.Current_ID = sT_Identity.Current_ID + 1;
                        db.Entry(sT_Identity).State = EntityState.Modified;
                        //await db.SaveChangesAsync();//保存
                    }
                }

                db.ST_Department.Add(sT_Department);
                await db.SaveChangesAsync();//保存
            }
            catch (DbUpdateException)
            {
                if (ST_DepartmentExists(sT_Department.Dept_ID))
                {
                    return Conflict();
                }
                else
                {
                    throw;
                }
            }

            return CreatedAtRoute("DefaultApi", new { id = sT_Department.Dept_ID }, sT_Department);
        }

        // DELETE: api/ST_Department/5
        [ResponseType(typeof(ST_Department))]
        public async Task<IHttpActionResult> DeleteST_Department(int id)
        {
            ST_Department sT_Department = await db.ST_Department.FindAsync(id);
            if (sT_Department == null)
            {
                return NotFound();
            }

            db.ST_Department.Remove(sT_Department);
            await db.SaveChangesAsync();

            return Ok(sT_Department);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_DepartmentExists(int id)
        {
            return db.ST_Department.Count(e => e.Dept_ID == id) > 0;
        }
    }
}
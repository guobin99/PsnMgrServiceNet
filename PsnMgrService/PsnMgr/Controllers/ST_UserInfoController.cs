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
using PsnMgr.Models;

namespace PsnMgr.Controllers
{
    public class ST_UserInfoController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_UserInfo
        public IQueryable<ST_UserInfo> GetST_UserInfo()
        {
            return db.ST_UserInfo;
        }

        // GET: api/ST_UserInfo/5
        [ResponseType(typeof(ST_UserInfo))]
        public async Task<IHttpActionResult> GetST_UserInfo(string id)
        {
            ST_UserInfo sT_UserInfo = await db.ST_UserInfo.FindAsync(id);
            if (sT_UserInfo == null)
            {
                return NotFound();
            }

            return Ok(sT_UserInfo);
        }

        // PUT: api/ST_UserInfo/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_UserInfo(string id, ST_UserInfo sT_UserInfo)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_UserInfo.User_No)
            {
                return BadRequest();
            }

            db.Entry(sT_UserInfo).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_UserInfoExists(id))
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

        // POST: api/ST_UserInfo
        [ResponseType(typeof(ST_UserInfo))]
        public async Task<IHttpActionResult> PostST_UserInfo(ST_UserInfo sT_UserInfo)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.ST_UserInfo.Add(sT_UserInfo);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                if (ST_UserInfoExists(sT_UserInfo.User_No))
                {
                    return Conflict();
                }
                else
                {
                    throw;
                }
            }

            return CreatedAtRoute("DefaultApi", new { id = sT_UserInfo.User_No }, sT_UserInfo);
        }

        // DELETE: api/ST_UserInfo/5
        [ResponseType(typeof(ST_UserInfo))]
        public async Task<IHttpActionResult> DeleteST_UserInfo(string id)
        {
            ST_UserInfo sT_UserInfo = await db.ST_UserInfo.FindAsync(id);
            if (sT_UserInfo == null)
            {
                return NotFound();
            }

            db.ST_UserInfo.Remove(sT_UserInfo);
            await db.SaveChangesAsync();

            return Ok(sT_UserInfo);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_UserInfoExists(string id)
        {
            return db.ST_UserInfo.Count(e => e.User_No == id) > 0;
        }
    }
}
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
    public class ST_IdentityController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_Identity
        public IQueryable<ST_Identity> GetST_Identity()
        {
            return db.ST_Identity;
        }

        // GET: api/ST_Identity/5
        [ResponseType(typeof(ST_Identity))]
        public async Task<IHttpActionResult> GetST_Identity(string id)
        {
            ST_Identity sT_Identity = await db.ST_Identity.FindAsync(id);
            if (sT_Identity == null)
            {
                return NotFound();
            }

            return Ok(sT_Identity);
        }

        // PUT: api/ST_Identity/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_Identity(string id, ST_Identity sT_Identity)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_Identity.Table_Name)
            {
                return BadRequest();
            }

            db.Entry(sT_Identity).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_IdentityExists(id))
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

        // POST: api/ST_Identity
        [ResponseType(typeof(ST_Identity))]
        public async Task<IHttpActionResult> PostST_Identity(ST_Identity sT_Identity)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.ST_Identity.Add(sT_Identity);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                if (ST_IdentityExists(sT_Identity.Table_Name))
                {
                    return Conflict();
                }
                else
                {
                    throw;
                }
            }

            return CreatedAtRoute("DefaultApi", new { id = sT_Identity.Table_Name }, sT_Identity);
        }

        // DELETE: api/ST_Identity/5
        [ResponseType(typeof(ST_Identity))]
        public async Task<IHttpActionResult> DeleteST_Identity(string id)
        {
            ST_Identity sT_Identity = await db.ST_Identity.FindAsync(id);
            if (sT_Identity == null)
            {
                return NotFound();
            }

            db.ST_Identity.Remove(sT_Identity);
            await db.SaveChangesAsync();

            return Ok(sT_Identity);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_IdentityExists(string id)
        {
            return db.ST_Identity.Count(e => e.Table_Name == id) > 0;
        }
    }
}
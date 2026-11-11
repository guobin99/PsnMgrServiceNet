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
    public class ST_PersonController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_Person
        public IQueryable<ST_Person> GetST_Person()
        {
            return db.ST_Person;
        }

        // GET: api/ST_Person/5
        [ResponseType(typeof(ST_Person))]
        public async Task<IHttpActionResult> GetST_Person(int id)
        {
            ST_Person sT_Person = await db.ST_Person.FindAsync(id);
            if (sT_Person == null)
            {
                return NotFound();
            }

            return Ok(sT_Person);
        }

        // PUT: api/ST_Person/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_Person(int id, ST_Person sT_Person)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_Person.Person_ID)
            {
                return BadRequest();
            }

            db.Entry(sT_Person).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_PersonExists(id))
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

        // POST: api/ST_Person
        [ResponseType(typeof(ST_Person))]
        public async Task<IHttpActionResult> PostST_Person(ST_Person sT_Person)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.ST_Person.Add(sT_Person);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                if (ST_PersonExists(sT_Person.Person_ID))
                {
                    return Conflict();
                }
                else
                {
                    throw;
                }
            }

            return CreatedAtRoute("DefaultApi", new { id = sT_Person.Person_ID }, sT_Person);
        }

        // DELETE: api/ST_Person/5
        [ResponseType(typeof(ST_Person))]
        public async Task<IHttpActionResult> DeleteST_Person(int id)
        {
            ST_Person sT_Person = await db.ST_Person.FindAsync(id);
            if (sT_Person == null)
            {
                return NotFound();
            }

            db.ST_Person.Remove(sT_Person);
            await db.SaveChangesAsync();

            return Ok(sT_Person);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_PersonExists(int id)
        {
            return db.ST_Person.Count(e => e.Person_ID == id) > 0;
        }
    }
}
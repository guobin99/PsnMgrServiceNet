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
    public class ST_CardController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_Card
        public IQueryable<ST_Card> GetST_Card()
        {
            return db.ST_Card;
        }

        // GET: api/ST_Card/5
        [ResponseType(typeof(ST_Card))]
        public async Task<IHttpActionResult> GetST_Card(int id)
        {
            ST_Card sT_Card = await db.ST_Card.FindAsync(id);
            if (sT_Card == null)
            {
                return NotFound();
            }

            return Ok(sT_Card);
        }

        // PUT: api/ST_Card/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_Card(int id, ST_Card sT_Card)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_Card.Person_ID)
            {
                return BadRequest();
            }

            db.Entry(sT_Card).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_CardExists(id))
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

        // POST: api/ST_Card
        [ResponseType(typeof(ST_Card))]
        public async Task<IHttpActionResult> PostST_Card(ST_Card sT_Card)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.ST_Card.Add(sT_Card);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                if (ST_CardExists(sT_Card.Person_ID))
                {
                    return Conflict();
                }
                else
                {
                    throw;
                }
            }

            return CreatedAtRoute("DefaultApi", new { id = sT_Card.Person_ID }, sT_Card);
        }

        // DELETE: api/ST_Card/5
        [ResponseType(typeof(ST_Card))]
        public async Task<IHttpActionResult> DeleteST_Card(int id)
        {
            ST_Card sT_Card = await db.ST_Card.FindAsync(id);
            if (sT_Card == null)
            {
                return NotFound();
            }

            db.ST_Card.Remove(sT_Card);
            await db.SaveChangesAsync();

            return Ok(sT_Card);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_CardExists(int id)
        {
            return db.ST_Card.Count(e => e.Person_ID == id) > 0;
        }
    }
}
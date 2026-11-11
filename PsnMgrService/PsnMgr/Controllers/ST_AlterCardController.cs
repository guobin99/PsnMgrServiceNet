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
    public class ST_AlterCardController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/ST_AlterCard
        public IQueryable<ST_AlterCard> GetST_AlterCard()
        {
            return db.ST_AlterCard;
        }

        // GET: api/ST_AlterCard/5
        [ResponseType(typeof(ST_AlterCard))]
        public async Task<IHttpActionResult> GetST_AlterCard(int id)
        {
            ST_AlterCard sT_AlterCard = await db.ST_AlterCard.FindAsync(id);
            if (sT_AlterCard == null)
            {
                return NotFound();
            }

            return Ok(sT_AlterCard);
        }

        // PUT: api/ST_AlterCard/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutST_AlterCard(int id, ST_AlterCard sT_AlterCard)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != sT_AlterCard.ID_KEY)
            {
                return BadRequest();
            }

            db.Entry(sT_AlterCard).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!ST_AlterCardExists(id))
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

        // POST: api/ST_AlterCard
        [ResponseType(typeof(ST_AlterCard))]
        public async Task<IHttpActionResult> PostST_AlterCard(ST_AlterCard sT_AlterCard)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.ST_AlterCard.Add(sT_AlterCard);
            await db.SaveChangesAsync();

            return CreatedAtRoute("DefaultApi", new { id = sT_AlterCard.ID_KEY }, sT_AlterCard);
        }

        // DELETE: api/ST_AlterCard/5
        [ResponseType(typeof(ST_AlterCard))]
        public async Task<IHttpActionResult> DeleteST_AlterCard(int id)
        {
            ST_AlterCard sT_AlterCard = await db.ST_AlterCard.FindAsync(id);
            if (sT_AlterCard == null)
            {
                return NotFound();
            }

            db.ST_AlterCard.Remove(sT_AlterCard);
            await db.SaveChangesAsync();

            return Ok(sT_AlterCard);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool ST_AlterCardExists(int id)
        {
            return db.ST_AlterCard.Count(e => e.ID_KEY == id) > 0;
        }
    }
}
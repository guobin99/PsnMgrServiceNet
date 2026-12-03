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
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers
{
    [BsRequireModule("meal", "订餐管理")]
    public class DC_OrderDataController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();

        // GET: api/DC_OrderData
        public IQueryable<DC_OrderData> GetDC_OrderData()
        {
            return db.DC_OrderData;
        }

        // GET: api/DC_OrderData/5
        [ResponseType(typeof(DC_OrderData))]
        public async Task<IHttpActionResult> GetDC_OrderData(int id)
        {
            DC_OrderData dC_OrderData = await db.DC_OrderData.FindAsync(id);
            if (dC_OrderData == null)
            {
                return NotFound();
            }

            return Ok(dC_OrderData);
        }

        // PUT: api/DC_OrderData/5
        [ResponseType(typeof(void))]
        public async Task<IHttpActionResult> PutDC_OrderData(int id, DC_OrderData dC_OrderData)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (id != dC_OrderData.ID_KEY)
            {
                return BadRequest();
            }

            db.Entry(dC_OrderData).State = EntityState.Modified;

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!DC_OrderDataExists(id))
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

        // POST: api/DC_OrderData
        [ResponseType(typeof(DC_OrderData))]
        public async Task<IHttpActionResult> PostDC_OrderData(DC_OrderData dC_OrderData)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            db.DC_OrderData.Add(dC_OrderData);
            await db.SaveChangesAsync();

            return CreatedAtRoute("DefaultApi", new { id = dC_OrderData.ID_KEY }, dC_OrderData);
        }

        // DELETE: api/DC_OrderData/5
        [ResponseType(typeof(DC_OrderData))]
        public async Task<IHttpActionResult> DeleteDC_OrderData(int id)
        {
            DC_OrderData dC_OrderData = await db.DC_OrderData.FindAsync(id);
            if (dC_OrderData == null)
            {
                return NotFound();
            }

            db.DC_OrderData.Remove(dC_OrderData);
            await db.SaveChangesAsync();

            return Ok(dC_OrderData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                db.Dispose();
            }
            base.Dispose(disposing);
        }

        private bool DC_OrderDataExists(int id)
        {
            return db.DC_OrderData.Count(e => e.ID_KEY == id) > 0;
        }
    }
}
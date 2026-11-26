using System.Threading.Tasks;
using TradeWeb.API.Models;

namespace TradeWeb.API.Repository
{
    public interface IWhatsAppRepository
    {
        public Task<dynamic> ChatBot(WhatsAppBotRequest req);
    }
}

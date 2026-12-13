using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Siphon.Services.Vpn;

namespace Siphon.Pages
{
    // Backs the VPN controls shown on several pages. Signed-in only, like every other page.
    public class VpnModel : PageModel
    {
        private readonly VpnService _vpn;

        public VpnModel(VpnService vpn) => _vpn = vpn;

        public void OnGet() { }

        public IActionResult OnGetStatus() => new JsonResult(_vpn.GetStatus());

        public async Task<IActionResult> OnPostSelectAsync(string channel, string id)
        {
            if (!IsChannel(channel) || string.IsNullOrEmpty(id)) return BadRequest();
            await _vpn.SelectAsync(channel, id);
            return new JsonResult(_vpn.GetStatus());
        }

        public async Task<IActionResult> OnPostRotateAsync(string channel)
        {
            if (!IsChannel(channel)) return BadRequest();
            await _vpn.RotateAsync(channel);
            return new JsonResult(_vpn.GetStatus());
        }

        private static bool IsChannel(string channel) =>
            channel is VpnService.MainChannel or VpnService.PawchiveChannel;
    }
}

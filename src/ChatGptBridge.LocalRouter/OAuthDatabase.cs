using Microsoft.EntityFrameworkCore;
namespace ChatGptBridge.LocalRouter;
public sealed class OAuthDatabase(DbContextOptions<OAuthDatabase> options) : DbContext(options) { }

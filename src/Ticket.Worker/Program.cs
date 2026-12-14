using Microsoft.EntityFrameworkCore;
using Ticket.Shared;
using Ticket.Worker;

var builder = Host.CreateApplicationBuilder(args);
var cs = builder.Configuration.GetConnectionString("TicketDb")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:TicketDb");
builder.Services.AddDbContext<TicketDbContext>(o => o.UseNpgsql(cs));
builder.Services.AddHostedService<BookingConsumer>();
await builder.Build().RunAsync();

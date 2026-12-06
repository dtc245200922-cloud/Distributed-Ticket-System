using Microsoft.EntityFrameworkCore;
using Ticket.Api;
using Ticket.Shared;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("TicketDb")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:TicketDb");
builder.Services.AddDbContext<TicketDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddHostedService<PendingBookingPublisher>();
var app = builder.Build();
await DatabaseSetup.InitializeAsync(app.Services, app.Logger);

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/events", async (TicketDbContext db, string? search) =>
{
    var query = db.Events.AsNoTracking().AsQueryable();
    if (!string.IsNullOrWhiteSpace(search))
        query = query.Where(e => EF.Functions.ILike(e.Name, $"%{search}%"));
    return Results.Ok(await query.OrderBy(e => e.Id).ToListAsync());
});
app.MapGet("/events/{id:int}", async (int id, TicketDbContext db) =>
{
    var item = await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id);
    return item is null ? Results.NotFound(new { error = "Event not found" }) : Results.Ok(item);
});
app.MapPost("/bookings", async (CreateBookingRequest request, TicketDbContext db) =>
{
    if (request.UserId < 1 || request.EventId < 1)
        return Results.BadRequest(new { error = "userId and eventId must be positive" });
    if (!await db.Users.AnyAsync(x => x.Id == request.UserId))
        return Results.BadRequest(new { error = "User does not exist" });
    if (!await db.Events.AnyAsync(x => x.Id == request.EventId))
        return Results.BadRequest(new { error = "Event does not exist" });

    var booking = new Booking { EventId = request.EventId, UserId = request.UserId };
    db.Bookings.Add(booking);
    await db.SaveChangesAsync();
    // Tuan 4: luu booking Pending; xu ly bat dong bo o cac tuan sau.
    return Results.Accepted($"/bookings/{booking.Id}", new { bookingId = booking.Id, status = booking.Status.ToString() });
});

app.MapGet("/bookings/{id:int}", async (int id, TicketDbContext db) =>
{
    var item = await db.Bookings.AsNoTracking()
        .Where(x => x.Id == id)
        .Select(x => new { x.Id, x.EventId, eventName = x.Event.Name, x.UserId,
            status = x.Status.ToString(), x.CreatedAtUtc, x.ProcessedAtUtc })
        .FirstOrDefaultAsync();
    return item is null ? Results.NotFound(new { error = "Booking not found" }) : Results.Ok(item);
});

app.MapGet("/users/{userId:int}/bookings", async (int userId, TicketDbContext db) =>
{
    if (!await db.Users.AnyAsync(x => x.Id == userId))
        return Results.NotFound(new { error = "User not found" });
    var items = await db.Bookings.AsNoTracking().Where(x => x.UserId == userId)
        .OrderByDescending(x => x.Id)
        .Select(x => new { x.Id, x.EventId, eventName = x.Event.Name,
            x.UserId, status = x.Status.ToString(), x.CreatedAtUtc, x.ProcessedAtUtc })
        .ToListAsync();
    return Results.Ok(items);
});

app.Run();

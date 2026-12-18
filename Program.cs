using System.Collections.Concurrent;
using System.ComponentModel;
using Dapper;
using Microsoft.Agents.AI;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using OllamaSharp;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

const string cadenaConexion =
    @"Server=(localdb)\MSSQLLocalDB;Database=Tienda;Trusted_Connection=True;TrustServerCertificate=True";

[Description("Busca clientes por nombre. Devuelve el clienteId, necesario para las demás herramientas.")]
async Task<string> BuscarCliente([Description("Nombre o parte del nombre")] string nombre)
{
    Console.WriteLine($"[herramienta] BuscarCliente({nombre})");
    using var cn = new SqlConnection(cadenaConexion);
    var r = (await cn.QueryAsync<Cliente>(
        "SELECT TOP 5 Id, Nombre FROM Clientes WHERE Nombre LIKE @n",
        new { n = $"%{nombre}%" })).ToList();

    if (r.Count == 0)
        return "No existe ningún cliente con ese nombre.";
    if (r.Count > 1)
        return "Hay varios clientes: " + string.Join("; ", r.Select(c => $"{c.Nombre} (clienteId={c.Id})")) +
               ". Pregunta al usuario cuál es.";
    return $"Cliente encontrado: {r[0].Nombre}, clienteId={r[0].Id}. " +
           "Ahora usa ese clienteId en ListarPedidosDeCliente o CalcularDeuda.";
}

[Description("Lista los pedidos de un cliente a partir de su Id.")]
async Task<string> ListarPedidosDeCliente([Description("Id del cliente")] int clienteId)
{
    using var cn = new SqlConnection(cadenaConexion);
    var r = (await cn.QueryAsync<Pedido>(
        "SELECT Numero, Estado, Total FROM Pedidos WHERE ClienteId = @clienteId ORDER BY FechaPedido DESC",
        new { clienteId })).ToList();
    return r.Count == 0 ? "El cliente no tiene pedidos."
        : string.Join("; ", r.Select(p => $"Pedido {p.Numero}: {p.Estado}, total {p.Total}"));
}

[Description("Calcula cuánto debe un cliente: suma de sus pedidos en estado 'Pendiente de pago'.")]
async Task<string> CalcularDeuda([Description("Id del cliente")] int clienteId)
{
    Console.WriteLine($"[herramienta] CalcularDeuda({clienteId})");
    try
    {
        using var cn = new SqlConnection(cadenaConexion);
        var total = await cn.ExecuteScalarAsync<decimal?>(
            "SELECT SUM(Total) FROM Pedidos WHERE ClienteId = @clienteId AND Estado = 'Pendiente de pago'",
            new { clienteId });
        return $"La deuda del cliente {clienteId} es {total ?? 0}.";
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[error] CalcularDeuda: {ex.Message}");
        return "No se pudo consultar la base de datos.";
    }
}

[Description("Solicita cancelar un pedido del usuario actual. NO cancela nada: crea una solicitud que el usuario debe confirmar con un botón. Úsala cuando el usuario pida cancelar un pedido.")]
async Task<string> SolicitarCancelacion([Description("Número del pedido a cancelar")] int numeroPedido)
{
    if (Contexto.ClienteId.Value is not int clienteId) return "No hay un usuario identificado.";

    using var con = new SqlConnection(cadenaConexion);
    var pedido = await con.QuerySingleOrDefaultAsync<Pedido>(
        "SELECT Numero, ClienteId, Estado, Total FROM Pedidos WHERE Numero = @numeroPedido AND ClienteId = @clienteId",
        new { numeroPedido, clienteId });

    if (pedido is null)
    {
        await Auditar(con, null, clienteId, "CancelarPedido", $"Pedido {numeroPedido} no encontrado en su cuenta", "Rechazada");
        return $"No encuentro el pedido {numeroPedido} en tu cuenta.";
    }

    var motivo = pedido.MotivoNoCancelable();
    if (motivo is not null)
    {
        await Auditar(con, null, clienteId, "CancelarPedido", $"Pedido {numeroPedido}: {motivo}", "Rechazada");
        return motivo;
    }

    await con.ExecuteAsync(
        @"INSERT INTO AccionesPendientes (Tipo, NumeroPedido, ClienteId, ExpiraEn)
          VALUES ('CancelarPedido', @numeroPedido, @clienteId, DATEADD(MINUTE, 5, SYSUTCDATETIME()))",
        new { numeroPedido, clienteId });

    return $"Solicitud creada para el pedido {numeroPedido} (total {pedido.Total}). Pregunta al usuario si confirma y dile que use el botón Confirmar. NO digas que el pedido fue cancelado: todavía no lo está.";
}

var modelo = new OllamaApiClient(new Uri("http://localhost:11434"), "qwen3:4b");

AIAgent agente = new ChatClientAgent(modelo,
    instructions: "Eres el asistente de una tienda. Usa SOLO las herramientas para obtener datos. " +
              "Los usuarios hablan de clientes por su nombre: nunca les pidas el Id, búscalo tú. " +
              "Para consultar pedidos o deudas de alguien: 1) llama a BuscarCliente con el nombre, " +
              "2) toma el clienteId del resultado, 3) llama a ListarPedidosDeCliente o CalcularDeuda con ese clienteId, " +
              "4) responde con el resultado. Nunca inventes datos. Responde en español y en pocas palabras.",
    name: "AsistenteTienda",
    tools:
    [
        AIFunctionFactory.Create(BuscarCliente),
        AIFunctionFactory.Create(ListarPedidosDeCliente),
        AIFunctionFactory.Create(CalcularDeuda),
        AIFunctionFactory.Create(SolicitarCancelacion)
    ]);

var sesiones = new ConcurrentDictionary<string, AgentSession>();

app.MapPost("/chat", async (Pregunta p, HttpRequest req) =>
{


    if (!int.TryParse(req.Headers["X-Cliente-Id"], out var clienteId))
        return Results.Unauthorized();

    Contexto.ClienteId.Value = clienteId;

    var conversacionId = p.ConversacionId ?? Guid.NewGuid().ToString();
    var claveSesion = $"{clienteId}:{conversacionId}";

    if (!sesiones.TryGetValue(claveSesion, out var sesion))
    {
        sesion = await agente.CreateSessionAsync();
        sesiones[claveSesion] = sesion;
    }

    var inicio = DateTime.UtcNow;
    var respuesta = await agente.RunAsync(p.Mensaje, sesion);

    using var con = new SqlConnection(cadenaConexion);
    var accion = await con.QueryFirstOrDefaultAsync<AccionPendienteDto>(
        @"SELECT TOP 1 Id, NumeroPedido FROM AccionesPendientes
      WHERE ClienteId = @clienteId AND Estado = 'Pendiente' AND CreadaEn >= @inicio
      ORDER BY CreadaEn DESC",
        new { clienteId, inicio });
    return Results.Ok(new { conversacionId, respuesta = respuesta.Text, accion });
});

app.MapGet("/salud", async () =>
{
    try
    {
        using var cn = new SqlConnection(cadenaConexion);
        var pedidos = await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Pedidos");
        return Results.Ok(new { db = "ok", pedidos });
    }
    catch (Exception ex)
    {
        return Results.Problem($"No se pudo conectar: {ex.Message}");
    }
});

app.MapGet("/prueba/cancelable/{numero:int}", async (int numero) =>
{
    using var con = new SqlConnection(cadenaConexion);
    var p = await con.QuerySingleOrDefaultAsync<Pedido>(
        "SELECT Numero, ClienteId, Estado, Total FROM Pedidos WHERE Numero = @numero",
        new { numero });

    if (p is null) return Results.NotFound();
    return Results.Ok(new { p.Numero, p.ClienteId, p.Estado, motivo = p.MotivoNoCancelable() });
});


app.MapPost("/acciones/{id:guid}/confirmar", async (Guid id, HttpRequest req) =>
{
    if (!int.TryParse(req.Headers["X-Cliente-Id"], out var clienteId))
        return Results.Unauthorized();

    using var con = new SqlConnection(cadenaConexion);
    await con.OpenAsync();
    using var tx = con.BeginTransaction();

    // Reclamar la acción de forma atómica: del mismo cliente, pendiente y vigente
    var numero = await con.QuerySingleOrDefaultAsync<int?>(
        @"UPDATE AccionesPendientes SET Estado = 'Confirmada'
          OUTPUT inserted.NumeroPedido
          WHERE Id = @id AND ClienteId = @clienteId AND Estado = 'Pendiente' AND ExpiraEn > SYSUTCDATETIME()",
        new { id, clienteId }, tx);

    if (numero is null)
    {
        await Auditar(con, tx, clienteId, "CancelarPedido", $"Acción {id} inexistente, ajena, usada o vencida", "Rechazada");
        tx.Commit();
        return Results.NotFound("La solicitud no existe, ya se usó o venció.");
    }

    var pedido = await con.QuerySingleAsync<Pedido>(
        "SELECT Numero, ClienteId, Estado, Total FROM Pedidos WHERE Numero = @numero AND ClienteId = @clienteId",
        new { numero, clienteId }, tx);

    // La regla se vuelve a validar: el estado pudo cambiar desde la solicitud
    var motivo = pedido.MotivoNoCancelable();
    if (motivo is not null)
    {
        await con.ExecuteAsync("UPDATE AccionesPendientes SET Estado = 'Rechazada' WHERE Id = @id", new { id }, tx);
        await Auditar(con, tx, clienteId, "CancelarPedido", $"Pedido {numero}: {motivo}", "Rechazada");
        tx.Commit();
        return Results.Conflict(motivo);
    }

    await con.ExecuteAsync("UPDATE Pedidos SET Estado = 'Cancelado' WHERE Numero = @numero", new { numero }, tx);
    await Auditar(con, tx, clienteId, "CancelarPedido", $"Pedido {numero} cancelado", "Ejecutada");
    tx.Commit();
    return Results.Ok(new { mensaje = $"Pedido {numero} cancelado." });
});

app.Run();

static Task Auditar(SqlConnection con, SqlTransaction? tx, int clienteId, string accion, string detalle, string resultado) =>
    con.ExecuteAsync(
        "INSERT INTO Auditoria (ClienteId, Accion, Detalle, Resultado) VALUES (@clienteId, @accion, @detalle, @resultado)",
        new { clienteId, accion, detalle, resultado }, tx);

record Pregunta(string Mensaje, string? ConversacionId);
class Cliente { public int Id { get; set; } public string Nombre { get; set; } = ""; }
class AccionPendienteDto { public Guid Id { get; set; } public int NumeroPedido { get; set; } }
class Pedido
{
    public int Numero { get; set; }
    public string Estado { get; set; } = "";
    public decimal Total { get; set; }

    // ... tus propiedades actuales (Numero, Estado, Total, FechaPedido, FechaEntrega)
    public int ClienteId { get; set; }

    // null = se puede cancelar; si no, devuelve el motivo
    public string? MotivoNoCancelable() =>
        Estado == "Pendiente de pago"
            ? null
            : $"El pedido está '{Estado}' y solo se cancelan los 'Pendiente de pago'.";
}

static class Contexto
{
    public static readonly AsyncLocal<int?> ClienteId = new();
}




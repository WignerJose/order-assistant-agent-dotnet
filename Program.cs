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
    @"Server=(localdb)\test;Database=test;Trusted_Connection=True;TrustServerCertificate=True";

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
        AIFunctionFactory.Create(CalcularDeuda)
    ]);

var sesiones = new ConcurrentDictionary<string, AgentSession>();

app.MapPost("/chat", async (Pregunta p) =>
{
    var id = p.ConversacionId ?? Guid.NewGuid().ToString();

    if (!sesiones.TryGetValue(id, out var sesion))
    {
        sesion = await agente.CreateSessionAsync();
        sesiones[id] = sesion;
    }

    var respuesta = await agente.RunAsync(p.Mensaje, sesion);
    return Results.Ok(new { conversacionId = id, respuesta = respuesta.Text });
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

app.Run();

record Pregunta(string Mensaje, string? ConversacionId);
class Cliente { public int Id { get; set; } public string Nombre { get; set; } = ""; }
class Pedido { public int Numero { get; set; } public string Estado { get; set; } = ""; public decimal Total { get; set; } }
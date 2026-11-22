using System.Text.Json;
using AriadnevFeed.Application.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AriadnevFeed.Infrastructure.Platform;

internal interface IEventDelivery
{
    string EventName { get; }
    Task HandleAsync(IServiceProvider services, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
}

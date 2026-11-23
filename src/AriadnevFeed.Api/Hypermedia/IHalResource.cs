namespace AriadnevFeed.Api.Hypermedia;

public interface IHalResource
{
    object Links { get; }

    object? Embedded => null;

    IReadOnlyDictionary<string, Template>? Templates => null;
}

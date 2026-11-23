namespace AriadnevFeed.Application.Ingestion;

public enum FetchFailureKind
{
    Timeout,
    HttpStatus,
    TooLarge,
    ParseError,
    BlockedAddress,
    Transport,
}

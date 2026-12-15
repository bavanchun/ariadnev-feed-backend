namespace AriadnevFeed.Application.Repositories.Queries;

/// <summary>The stars gained by a ranking's stored rows of one primary language.</summary>
public sealed record LanguageGain(string Language, long Gain);

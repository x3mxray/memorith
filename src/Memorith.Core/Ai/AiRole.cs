namespace Memorith.Core.Ai;

/// <summary>
/// The job a model is used for. Each role maps to a provider and model in the <c>Ai:Roles</c>
/// configuration section (ADR-0004); domain code asks for a role, never for a model name.
/// </summary>
public enum AiRole
{
    /// <summary>Fact extraction from text signals (Extraction Worker).</summary>
    Extraction,

    /// <summary>Ambiguous ADD / UPDATE / DELETE decisions in the write cycle.</summary>
    Consolidation,

    /// <summary>Optional LLM rerank of recommendation candidates, opt-in per slot.</summary>
    Rerank,

    /// <summary>Embeddings for facts, products and profiles.</summary>
    Embedding,

    /// <summary>Admin playground runs. Counted against the tenant budget, reported separately.</summary>
    Playground,

    /// <summary>
    /// The site's consultant chat (<c>POST /v1/assistant/{guestRef}/turns</c>, the conversation path). Never used on
    /// the recommendations read path.
    /// </summary>
    Assistant,

    /// <summary>
    /// Answers a visitor's question from the tenant's catalog, with numbered sources (<c>POST /v1/ask</c>, T4d.11).
    /// Its own role because its prompt carries the whole catalog and its answer the citations, so it may want another
    /// model or output cap than the chat. Never used on the recommendations read path.
    /// </summary>
    Ask,
}

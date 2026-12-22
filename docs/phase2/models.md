# Models (Phase 2)

All model calls go through one entry point, `IModels`. Code asks for a role, never for a
model name. Configuration decides which model serves each role.

```csharp
var answer = await models.Chat(ModelRole.Answer).CompleteAsync(new ChatRequest(system, prompt, "ask"));
var vectors = await models.Embedding.EmbedAsync(chunks, EmbeddingPurpose.Document);
```

## Roles and defaults (decisions D1, D2)

| Role | Default model | Effort | Used for |
|---|---|---|---|
| `Extraction` | Claude Haiku 5.5 (`claude-haiku-5-5`) | medium | Entities and relations from each chunk (many calls) |
| `Answer` | Claude Opus 5.5 (`claude-opus-5-5`) | high | Cited answers |
| `Judge` | Claude Opus 5.5 | high | Grading answers in the evaluation |
| Embedding | `nomic-embed-text` v1.5 (768 values) on TEI | — | Vectors for chunks and questions |
| Re-ranker (M15) | `BAAI/bge-reranker-base` on TEI; off by default | — | Re-orders hybrid search's candidates ([reranking.md](reranking.md)) |

*Effort* sets how much the model thinks before answering: more effort is better on hard
questions and costs more tokens.

The 50-record test in M9 checks D1: Haiku's extractions are compared with Opus's before
the full run ([extraction.md](extraction.md#the-50-record-test-decision-d1)).

## Providers

| Provider | Kind | Notes |
|---|---|---|
| `Claude` | chat | Official Anthropic SDK. JSON answers follow a schema (structured output). Long system prompts can be cached. Opus gets the server-side *refusal fallback*: if it declines in a category that has a recommended fallback model, that model answers in the same call. Haiku 5.5 has no such fallback. |
| `Local` | chat | A free model on this machine: llama.cpp serving Qwen3.5 4B, the `chat` service (compose profile `local-chat`). One model serves every role. The server forces JSON answers to follow the schema. It accepts the same request as Ollama, so an Ollama server also works. Weaker and slower than Claude ([local-model.md](local-model.md)). |
| `Tei` | embedding | Default. Hugging Face Text Embeddings Inference, the `embeddings` service in Docker Compose. Runs on the CPU: no cost per call, no text leaves the machine. Adds the `search_document:` / `search_query:` prefixes that nomic expects and returns vectors of length 1. |
| `Ollama` | embedding | The alternative: the same model on an Ollama server. Not in Docker Compose. |
| `Tei` (re-ranker) | re-ranker | The `reranker` service, compose profile `rerank`. A cross-encoder on the CPU; no cost per call. |
| `Fake` | all | For tests and for running without a key or cost. Chat answers are canned. Embeddings are word hashes, so texts that share words get similar vectors. The re-ranker scores word overlap. |

## Settings

| Environment variable | Default |
|---|---|
| `ANTHROPIC_API_KEY` | none. Put it in `.env` only (git ignores `.env`). |
| `Ai__Chat__Provider` (`AI_CHAT_PROVIDER` in `.env`) | `Claude` (or `Local`, `Fake`) |
| `Ai__Chat__Local__Url`, `__Model`, `__MaxTokens` | `http://chat:8080`, `qwen3.5-4b`, `1500` |
| `Ai__Chat__Roles__{Role}__Model`, `__Effort` | see the table above |
| `Ai__Embedding__Provider`, `__Model`, `__Dimensions`, `__Url` | `Tei`, `nomic-ai/nomic-embed-text-v1.5`, `768`, `http://embeddings:80` |
| `Ai__Rerank__Provider` (`AI_RERANK_PROVIDER`), `__Model`, `__Url` | `None`, `BAAI/bge-reranker-base`, `http://reranker:80` |
| `Ai__Prices__{model}__Input`, `__Output`, `__CacheRead`, `__CacheWrite` | USD per million tokens, see below |

Services start without a key. Only a call that needs Claude fails when the key is missing.

## Cost log

Every call, successful or failed, adds a row to `ModelCalls`. The row holds the role,
the operation, the model, the input and output tokens, cache reads and writes, the cost
in USD, the duration, and the error if any. The cost uses the model that actually answered,
because a refusal fallback can hand the call to another model.

`GET /ai/usage` (admin) adds the rows up per role and model and gives the total cost. The
report takes its "total indexing cost" from here.

| Model | Input | Output | Cache read | Cache write (5 min) |
|---|---|---|---|---|
| Claude Opus 5.5 | $4 | $20 | $0.20 | $5 |
| Claude Haiku 5.5 | $0.10 | $0.50 | $0.01 | $0.125 |
| TEI, Ollama, Local, Fake | free | free | | |

Prices are USD per million tokens, from Anthropic's pricing page in December 2026.
Haiku 5.5 costs 5 times more for prompts above 100K tokens. Our prompts are one chunk,
far below that. A model with no configured price is logged with no cost and counted as
"unpriced".

`ModelCalls` exists only on PostgreSQL (decision D4). On SQL Server, `/ai/usage` answers 501.

## Why TEI rather than Ollama (decision D2)

Both serve the same `nomic-embed-text` model on the CPU. We measured both images before
choosing:

| | TEI (CPU) | Ollama |
|---|---|---|
| Image (compressed) | 228 MB | 3.3 GB (it ships GPU libraries) |
| Built for | embeddings only | running LLMs, embeddings on the side |
| Memory while indexing | about 3 GB | not measured |

Ollama's main feature is running LLMs. We use Claude for those (and, for the free option,
llama.cpp, whose image is 316 MB), and disk space is tight on the development machine. On this machine TEI embeds 450 (long chunks) to 900 (short
texts) tokens per second, so the first full index of about 2.5 million tokens takes about an
hour and a half. After that only new or changed text is embedded.
The `Ollama` provider stays available with one setting (`Ai__Embedding__Provider=Ollama`).

A hosted embedding API was the other alternative. It is faster but costs money per call and
sends every page out of the network. Local embedding is free, and its vectors are cached by
content hash, so each text is embedded once.

# A free local chat model (optional)

Claude answers questions by default (decision D1), and that costs money. This option runs a
small open model on the same machine instead: no API key, no cost, no text leaves the network.

| | |
|---|---|
| Model | Qwen3.5 4B, 4-bit (`unsloth/Qwen3.5-4B-GGUF`, 2.7 GB, Apache 2.0 licence) |
| Server | llama.cpp, official CPU image (316 MB to download), the `chat` service |
| Memory | about 3 GB, limited to 6 GB |
| Code | `LocalChatModel`, chosen with `AI_CHAT_PROVIDER=Local` |

## Use it

```bash
docker compose --profile local-chat up -d chat      # the first start downloads the model
AI_CHAT_PROVIDER=Local AI_QUERY_TIMEOUT_SECONDS=120 docker compose up -d api   # only the API: the workers keep their setting
```

The longer timeout matters. With the model using the CPU, the embedding server can need more than
the usual 10 seconds, and the search would then use keywords only and miss pages.

`/ask` and the Ask page work as before. To go back, start the API again without
`AI_CHAT_PROVIDER=Local`, and stop the server with `docker compose stop chat`.

## The evaluation with this model

```powershell
powershell -ExecutionPolicy Bypass -File scripts\run-local-eval.ps1
```

It asks the 30 questions in both modes (about 3.5 hours on a laptop CPU), free of charge. It
starts Docker if needed, pauses the workers to free memory, saves every answer, and puts the
normal stack back at the end. If it is interrupted, run it again and it continues. The results
go to `eval/results/small-local/` and `eval/results/graph-local/`.

## Trial: four questions

Run on 2026-12-22, one question of each kind, compared by hand with the expected answers:

| Question | Mode | Time | Result |
|---|---|---:|---|
| sf01, single fact: previous number of CSC311H1 | RAG | 229 s | **Correct**: CSC411H1, cited |
| ms01, multi-source: eigenvalues at MIT and Toronto | RAG | 154 s | **Correct**: both sites cited |
| ls01, listing: resource types of MIT 8.03SC | GraphRAG | 195 s | **Partly correct**: 4 of 5, without "Instructor Insights" |
| mh01, multi-hop: minimum grade in CSC148H1 | GraphRAG | 254 s | **Wrong**: "The sources do not say" |

An unanswerable question (un02, the tuition fee of CSC311H1) was refused, as it should be.

- For ls01 and mh01, the first source held the full answer: retrieval worked and the small model
  missed it. A stronger model should do better.
- In a first try, sf01 was refused. The PC was overloaded, the embedding server missed the 10-second
  limit, and keyword search alone did not find the page. That is why the limit is now a setting.
- Four questions cannot compare the two modes, or give a correctness score.

## How it fits in

- The prompts, the JSON schema and the citation check are the same as for Claude. A quote that
  is not in its source is removed, whichever model wrote it.
- The server only lets the model write JSON that follows the schema.
- Temperature is 0, so an evaluation can be repeated. Hidden reasoning is off, because on a CPU
  it would add minutes to every question. An answer has at most 1,500 tokens.
- Calls are in the usage log with provider `Local` and cost $0.

Why llama.cpp and not Ollama: the same models, but its image is 316 MB instead of 3.5 GB. Both
accept the request we send, so `Ai__Chat__Local__Url` can also point at an Ollama server.

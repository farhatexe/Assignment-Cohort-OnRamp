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

## How it fits in

- The prompts, the JSON schema and the citation check are the same as for Claude. A quote that
  is not in its source is removed, whichever model wrote it.
- The server only lets the model write JSON that follows the schema.
- Temperature is 0, so an evaluation can be repeated. Hidden reasoning is off, because on a CPU
  it would add minutes to every question. An answer has at most 1,500 tokens.
- Calls are in the usage log with provider `Local` and cost $0.

Why llama.cpp and not Ollama: the same models, but its image is 316 MB instead of 3.5 GB. Both
accept the request we send, so `Ai__Chat__Local__Url` can also point at an Ollama server.

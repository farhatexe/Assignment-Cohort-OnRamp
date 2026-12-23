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

It asks the 30 questions in both modes (about 2 hours on a laptop CPU, longer if it is busy), free of charge. It
starts Docker if needed, pauses the workers to free memory, saves every answer, and puts the
normal stack back at the end. If it is interrupted, run it again and it continues. The results
go to `eval/results/small-local/` and `eval/results/graph-local/`.

## Results on the 30 questions

Run on 2026-12-22: 60 answers, no errors, about 2 minutes each on an idle PC, $0. On 2026-12-23 the
GraphRAG questions affected by a fix were asked again ([below](#asked-again-after-a-fix)).
Share of **correct** answers:

| Category | Questions | RAG | GraphRAG |
|---|---:|---:|---:|
| single fact | 10 | 100% | 100% |
| multi-source | 6 | 50% (+33% partly) | **83%** (+17% partly) |
| multi-hop | 8 | **38%** | 12% |
| listing | 2 | **100%** | 50% (+50% partly) |
| unanswerable (refused, as it should be) | 4 | 100% | 100% |
| **overall** | 30 | **73%** (+7% partly) | 70% (+7% partly) |

**Who graded:** Claude Code read each answer with the rubric of the paid judge, with the mode names
hidden (not fully blind: the run's log had already shown which mode refused which question). It is not
the paid judge. The author checked 10 GraphRAG answers by hand and agreed
with all 10 grades (seeing the grades while checking). Refusals and
the unanswerable questions are graded by a fixed rule. The verdicts and reasons are in `grades.csv`
in each results folder.

- **Good at one page:** every single-fact answer is right, and nothing was invented for the four
  questions without an answer.
- **Weak at two steps:** multi-hop questions fail in both modes, mostly with "The sources do not
  say", even when the needed passages are in front of the model.
- The two modes differ by one question out of 30: neither is the winner overall.

Why GraphRAG does not win here: [rag-vs-graphrag.md](rag-vs-graphrag.md#graded-answers).

### Asked again after a fix

The first run showed that graph mode left out part of long course pages (ls02), and that was fixed.
- **15 GraphRAG questions** then got different sources, and were asked again.
- **13 answers were kept:** the model would see exactly the same input. Two more such questions (sf02,
  mh04) were asked again as a control, and both answers came back word for word the same.
- **Result:** ls02 went from wrong to correct, so GraphRAG went from 67% to 70%. No verdict got worse,
  though ms04 became less detailed. The new answers were graded knowing they were GraphRAG's.

An earlier trial taught one thing: on an overloaded PC the embedding server missed its 10-second
limit, search used keywords only, and sf01 was refused. That is why the limit is now a setting.

## How it fits in

- The prompts, the JSON schema and the citation check are the same as for Claude. A quote that
  is not in its source is removed, whichever model wrote it.
- The server only lets the model write JSON that follows the schema.
- Temperature is 0, so an evaluation can be repeated. Hidden reasoning is off, because on a CPU
  it would add minutes to every question. An answer has at most 1,500 tokens.
- Calls are in the usage log with provider `Local` and cost $0.

Why llama.cpp and not Ollama: the same models, but its image is 316 MB instead of 3.5 GB. Both
accept the request we send, so `Ai__Chat__Local__Url` can also point at an Ollama server.

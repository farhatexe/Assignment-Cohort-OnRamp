# PostgreSQL 17 with the pgvector extension (vector search for Phase 2).
# Same Alpine base as Phase 1's postgres:17-alpine, so an existing data volume stays readable
# (a Debian-based image would sort text differently and need its indexes rebuilt).
FROM postgres:17-alpine

ARG PGVECTOR_VERSION=0.8.7

# Build pgvector from its release tag, then remove the build tools.
# OPTFLAGS="": no CPU-specific instructions, so the image runs on any x86-64 or ARM machine.
# with_llvm=no: skip JIT bitcode (it would need the exact LLVM version Postgres was built with).
RUN apk add --no-cache --virtual .build-deps git build-base \
    && git clone --depth 1 --branch "v${PGVECTOR_VERSION}" https://github.com/pgvector/pgvector.git /tmp/pgvector \
    && make -C /tmp/pgvector OPTFLAGS="" with_llvm=no \
    && make -C /tmp/pgvector install with_llvm=no \
    && rm -rf /tmp/pgvector \
    && apk del .build-deps

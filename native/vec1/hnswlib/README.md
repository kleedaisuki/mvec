# Vendored hnswlib

These are the header-only sources and license from
[hnswlib v0.8.0](https://github.com/nmslib/hnswlib/tree/3f3429661187e4c24a490a0f148fc6bc89042b3d)
(Apache-2.0). mvec adds an explicit per-search `ef` overload to
`hnswalg.h`; the original virtual API still uses the configured default.
Keeping the parameter in the call avoids mutating a shared index on the
query path. The mvec adapter is `../mvec_hnsw.cpp`.

The parallel bootstrap path also serializes the shared level generator and
reads the entry-point fields under the existing global mutex.

Checkpoint entry points accept filesystem paths to support Windows Unicode
paths. A failed checkpoint load can unwind a partially allocated link list,
and saving reports file output failures. Initial allocation stages ownership
before publishing storage; resize initializes new link-list slots so ordinary
level-zero points and unused capacity can share the same cleanup path.

Default console diagnostics use stdio so the native module needs file streams
but avoids the newer libstdc++ symbol for initializing global iostreams
([GCC PR108969](https://gcc.gnu.org/bugzilla/show_bug.cgi?id=108969)).

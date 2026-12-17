# Engine API

The Engine API documents engine internals, for people who change the engine itself. It covers the internal types and
members of the Gameplay API's assemblies and of `WolfEngine.Runtime`, and their public types that are not part of the
Gameplay API.

Games cannot use internal types and members, and they change between releases without notice. Private members are
left out. Internal members of a type that the [Gameplay API](../gameplay/index.md) documents are not listed here; read
them in the source.

A namespace can have types in more than one section, and each section lists only its own types of it.

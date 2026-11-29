// LoadMetadata.h — loads global-metadata.dat for a subcommand.
#pragma once

#include "../../dll/src/il2cpp/MetadataParser.h"

#include <cstdio>
#include <string>

namespace Discrete::Cli {

// Parser::LoadFromPath, plus a stderr note when the parser had to drop a table.
// The parser's own WARN lines go to the DLL log, which the CLI does not have, and
// a dropped table otherwise reads as a game without types, fields or methods.
inline bool LoadMetadata(IL2CPP::Metadata::Parser& p, const std::wstring& path) {
    if (!p.LoadFromPath(path)) return false;
    if (p.tablesDegraded()) {
        std::fprintf(stderr,
            "metadata-cli: note — version %d metadata: at least one table failed its "
            "size / layout check and was dropped, so types, fields, methods or images "
            "may be missing or empty below\n",
            p.version());
    }
    return true;
}

}  // namespace Discrete::Cli

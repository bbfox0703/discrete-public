// MetadataTypeMatch.h — the TypeDefinition of one class, and of no other.
//
// A name is not an identity: every nested type has an empty namespace and a leaf
// name, so "State" may be a dozen types, and two images may declare the same full
// name. A class is its image plus its token, or its whole declaring chain with the
// namespace of the outermost type. What these do not single out is refused, because
// a caller reads a type's literals from the answer and shows them as another's.
//
// Offline and runtime-free: a template over the parser's query surface.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace Discrete::IL2CPP::Metadata {

struct TypeIdentity {
    std::string              image;             // with or without ".dll"; empty = not known
    bool                     imageRequired = false;   // an image that a present image table lacks is a miss
    std::uint32_t            token = 0;         // 0 = not known
    std::string              ns;                // of the outermost type
    std::vector<std::string> chain;             // outermost first; the type itself is the last
    bool                     chainKnown = true; // false: only the last entry is certain

    // "Outer/Mid/Leaf" as the class walkers spell a nested type.
    static std::vector<std::string> SplitChain(const std::string& path) {
        std::vector<std::string> out;
        std::size_t from = 0;
        for (;;) {
            const std::size_t slash = path.find('/', from);
            out.push_back(path.substr(from, slash == std::string::npos ? slash : slash - from));
            if (slash == std::string::npos) return out;
            from = slash + 1;
        }
    }
};

template <typename TypeDef>
struct TypeMatch {
    std::optional<TypeDef> type;
    bool                   ambiguous = false;
};

inline std::string ImageKey(std::string name) {
    if (name.size() > 4) {
        std::string tail = name.substr(name.size() - 4);
        std::transform(tail.begin(), tail.end(), tail.begin(),
                       [](unsigned char c) { return static_cast<char>(c >= 'A' && c <= 'Z' ? c + 32 : c); });
        if (tail == ".dll") name.resize(name.size() - 4);
    }
    return name;
}

// The type's own chain, outermost first, equals the identity's.
template <typename P, typename TypeDef>
bool HasChain(const P& mp, const TypeDef& leaf, const TypeIdentity& id) {
    if (leaf.name != id.chain.back()) return false;
    TypeDef cur = leaf;
    for (std::size_t i = id.chain.size() - 1; i > 0; --i) {
        const std::int32_t parent = mp.GetDeclaringTypeIndex(cur.index);
        if (parent < 0) return false;
        auto up = mp.GetTypeDefinition(parent);
        if (!up || up->name != id.chain[i - 1]) return false;
        cur = *up;
    }
    return cur.ns == id.ns && mp.GetDeclaringTypeIndex(cur.index) < 0;
}

template <typename P>
auto FindTypeDefinition(const P& mp, const TypeIdentity& id) {
    using TypeDef = typename P::TypeDefView;
    TypeMatch<TypeDef> out;
    if (id.chain.empty() || id.chain.back().empty()) return out;

    // The image's rows. Without an image table (metadata v24.0 / v24.1) every row.
    std::int64_t from = 0;
    std::int64_t to   = static_cast<std::int64_t>(mp.TypeDefinitionCount());
    bool inImage = false;
    if (!id.image.empty() && mp.ImageCount() > 0) {
        const std::string key = ImageKey(id.image);
        int hits = 0;
        std::int64_t start = 0, count = 0;
        for (std::uint32_t i = 0; i < mp.ImageCount(); ++i) {
            auto im = mp.GetImage(static_cast<std::int32_t>(i));
            if (!im || ImageKey(im->name) != key) continue;
            ++hits;
            start = im->typeStart;
            count = im->typeCount;
        }
        if (hits == 1 && start >= 0 && start <= to) {
            inImage = true;
            from = start;
            to   = std::min(to, start + count);
        }
    }
    if (!inImage && id.imageRequired && mp.ImageCount() > 0) return out;

    const auto at = [&](std::int64_t i) { return mp.GetTypeDefinition(static_cast<std::int32_t>(i)); };

    // A token is unique inside its image. The name is compared too: a token of
    // another build's metadata file would point at some other type.
    if (inImage && id.token != 0) {
        const auto matches = [&](const auto& td) {
            return td && td->token == id.token && td->name == id.chain.back();
        };
        // Rows are in token order as a rule.
        const std::int64_t row = static_cast<std::int64_t>(id.token & 0x00FFFFFFu) - 1;
        for (std::int64_t guess = from + std::max<std::int64_t>(row - 1, 0); guess <= from + row && guess < to; ++guess) {
            if (auto td = at(guess); matches(td)) {
                out.type = *td;
                return out;
            }
        }
        for (std::int64_t i = from; i < to; ++i) {
            if (auto td = at(i); matches(td)) {
                out.type = *td;
                return out;
            }
        }
    }
    if (!id.chainKnown) return out;

    for (std::int64_t i = from; i < to; ++i) {
        auto td = at(i);
        if (!td || !HasChain(mp, *td, id)) continue;
        if (out.type) {
            out.type.reset();
            out.ambiguous = true;
            return out;
        }
        out.type = *td;
    }
    return out;
}

}  // namespace Discrete::IL2CPP::Metadata

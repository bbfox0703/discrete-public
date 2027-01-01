// ClassTreeList.h — a class and the classes nested in it, as rows of a class list.
//
// il2cpp_class_from_name does not answer for a nested type: its namespace is empty and
// its leaf name may be that of a dozen others. Its outer class leads to it. What has been
// listed is told by the class pointer, since a name is not an identity.
//
// A lookup by name in one image also finds a class another image took over (a type
// forwarder: UnityEngine.dll answers for the classes of the UnityEngine modules), so the
// image asked does not tell where a class belongs.
//
// Runtime-free: the caller passes in how a row is filled and how nested classes are read.
#pragma once

#include <cstddef>
#include <utility>

namespace Discrete::IL2CPP {

// Whether the list of `image` has `klass`, `own` being the image the runtime names for
// it. A class of no known image is kept: two rows for it are better than none.
template <typename Image>
bool BelongsToImage(const Image* own, const Image* image) {
    return own == nullptr || own == image;
}

// Appends `klass`, then what is nested in it at any depth, each unless `listed` has it.
// `describe(klass, row)` fills a row whose `klass` member is the class. `nextNested(outer,
// &iter)` gives one nested class per call and nullptr after the last.
template <typename Klass, typename Rows, typename Listed, typename DescribeFn, typename NextNestedFn>
void AppendClassTree(Klass* klass, Rows& out, Listed& listed, DescribeFn&& describe, NextNestedFn&& nextNested) {
    const auto add = [&](Klass* k) {
        if (k == nullptr || !listed.insert(k).second) return;
        typename Rows::value_type row;
        if (describe(k, row)) out.push_back(std::move(row));
    };
    std::size_t at = out.size();
    add(klass);
    for (; at < out.size(); ++at) {
        Klass* const outer = out[at].klass;   // adding rows moves them
        void* iter = nullptr;
        while (Klass* inner = nextNested(outer, &iter)) add(inner);
    }
}

}  // namespace Discrete::IL2CPP

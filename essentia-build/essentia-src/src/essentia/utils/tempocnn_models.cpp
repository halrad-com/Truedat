/*
 * truedat x9: which TempoCNN models this build carries.
 *
 * The weights are generated into tempocnn_models/<model>.inc by
 * essentia-build/tempocnn/gen_weights.py from the committed .bin, and included
 * here rather than compiled as translation units of their own: a build then
 * carries exactly the models its FLAGS asked for, instead of whichever
 * generated files happen to be sitting in the source tree.
 *
 *   deeptemp      always, unless -DTEMPOCNN_NO_DEEPTEMP
 *   deepsquare    only with -DTEMPOCNN_WITH_DEEPSQUARE (about four times
 *                 deeptemp's arithmetic and four times its weights; built for
 *                 the cost measurement, not shipped)
 *
 * Asking the extractor for a model this build does not carry is refused by name
 * (tempocnn_net.h's model list), not by a missing symbol at link time.
 */

#include "tempocnn_net.h"

namespace essentia {
namespace tempocnn {

#ifndef TEMPOCNN_NO_DEEPTEMP
#include "tempocnn_models/deeptemp.inc"
#endif

#ifdef TEMPOCNN_WITH_DEEPSQUARE
#include "tempocnn_models/deepsquare.inc"
#endif

// The one place the models are handed to the network's list. tempocnn_net.h
// calls this through ensureModels(), so this object file is referenced and the
// linker keeps it: left to start-up objects, a static library would drop it and
// the build would carry no models at all.
void registerBuiltinModels() {
#ifndef TEMPOCNN_NO_DEEPTEMP
  add_deeptemp();
#endif
#ifdef TEMPOCNN_WITH_DEEPSQUARE
  add_deepsquare();
#endif
}

} // namespace tempocnn
} // namespace essentia

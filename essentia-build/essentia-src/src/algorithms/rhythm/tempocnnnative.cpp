/*
 * truedat x9 (output-x64.9): TempoCNN's tempo, computed without TensorFlow.
 * See tempocnnnative.h.
 */

#include "tempocnnnative.h"

using namespace std;

namespace essentia {
namespace standard {

const char* TempoCNNNative::name = "TempoCNNNative";
const char* TempoCNNNative::category = "Rhythm";
const char* TempoCNNNative::description = DOC(
  "This algorithm estimates tempo with a TempoCNN model, running the network "
  "itself rather than through TensorFlow.\n"
  "\n"
  "The front end is Essentia's own and unchanged: the input is framed as "
  "FrameCutter does with its defaults (1024 samples every 512, the first frame "
  "centered on sample 0), and each frame's mel bands come from "
  "TensorflowInputTempoCNN. Patches of 256 frames every 128 are standardized "
  "and run through the model, a last partial patch is discarded, and the global "
  "tempo is the tempo most patches chose - the same majority vote as TempoCNN. "
  "`agreement` is the share of patches that chose it, which is a confidence "
  "measure. The input must be mono and sampled at 11025 Hz.\n"
  "\n"
  "The model's weights are compiled into the build, so no model file is read; "
  "`model` selects among the models the build carries and the algorithm says "
  "which those are if it is asked for another. The output tempo is an integer "
  "number of BPM: the model has one class per BPM from 30 up.\n"
  "\n"
  "A patch whose mel bands are all the same value carries no signal - digital "
  "silence, or a constant - and does not vote. The network answers such a patch "
  "with a tempo like any other, but that answer measures nothing, so counting "
  "it would let a silent passage pull the vote and a silent track carry a "
  "tempo.\n"
  "\n"
  "globalTempo is 0 and the per-patch outputs are empty when there was nothing "
  "to vote on: the input was shorter than one patch (about 11.9 seconds), or no "
  "patch carried signal. The streaming form then produces nothing at all, so a "
  "pool it feeds has neither key rather than a zero.\n"
  "\n"
  "The model is often right about the pulse and an octave out, so beside the "
  "global tempo the algorithm reports its two octave relatives: the strongest "
  "tempo within 4% of half the global tempo and of double it, each with a "
  "strength - the relative's share of the distribution summed over the voting "
  "patches, divided by the global tempo's own share. Nothing is chosen and no "
  "threshold is applied: a strength of 0.001 is reported as 0.001, and one "
  "above 1 as it is. A relative off the model's 30-285 BPM scale is reported "
  "as 0 by the standard form and not produced at all by the streaming form.\n"
  "\n"
  "References:\n"
  "\n"
  "1. Hendrik Schreiber, Meinard Muller, A Single-Step Approach to Musical "
  "Tempo Estimation Using a Convolutional Neural Network Proceedings of the "
  "19th International Society for Music Information Retrieval Conference "
  "(ISMIR), Paris, France, Sept. 2018.\n"
  "\n"
  "2. Original models and code at https://github.com/hendriks73/tempo-cnn\n"
  "\n"
  "3. Supported models at https://essentia.upf.edu/models/\n\n");


TempoCNNNative::TempoCNNNative() : _melInput(0), _melFrames(0), _melBase(0), _nextPatch(0), _silentPatches(0) {
  declareInput(_signal, "signal", "the input audio signal, mono, sampled at 11025 Hz");
  declareOutput(_globalTempo, "globalTempo", "the tempo most patches chose [bpm]");
  declareOutput(_agreement, "agreement", "the share of patches that chose it [0,1]");
  declareOutput(_localTempo, "localTempo", "each patch's tempo [bpm]");
  declareOutput(_localTempoProbs, "localTempoProbabilities", "the probability each patch's tempo won with");
  declareOutput(_halfTempo, "halfTempo", "the strongest tempo within 4% of half the global tempo [bpm]; 0 when that is off the scale or nothing voted");
  declareOutput(_halfStrength, "halfStrength", "its evidence divided by the global tempo's own, summed over the voting patches; no threshold is applied");
  declareOutput(_doubleTempo, "doubleTempo", "the strongest tempo within 4% of double the global tempo [bpm]; 0 when that is off the scale or nothing voted");
  declareOutput(_doubleStrength, "doubleStrength", "its evidence divided by the global tempo's own, summed over the voting patches; no threshold is applied");

  _melInput = AlgorithmFactory::create("TensorflowInputTempoCNN");
  _bands.resize(tempocnn::kBands);
  _patch.resize((size_t)(tempocnn::kBands * tempocnn::kPatchFrames));
  _probs.resize((size_t)tempocnn::kClasses);
}


TempoCNNNative::~TempoCNNNative() {
  delete _melInput;
}


void TempoCNNNative::configure() {
  _model = parameter("model").toString();
  if (!_net.load(_model)) throw EssentiaException(_net.why());
  reset();
}


void TempoCNNNative::reset() {
  Algorithm::reset();
  _mel.clear();
  _melFrames = 0;
  _melBase = 0;
  _nextPatch = 0;
  _silentPatches = 0;
  _local.clear();
  _localProbs.clear();
  _sum.assign((size_t)tempocnn::kClasses, 0.0);
}


void TempoCNNNative::pushFrame(const vector<Real>& frame) {
  _melInput->input("frame").set(frame);
  _melInput->output("bands").set(_bands);
  _melInput->compute();

  _mel.insert(_mel.end(), _bands.begin(), _bands.end());
  _melFrames++;

  // every patch the new frame completed
  while (_melBase + _melFrames >= _nextPatch * tempocnn::kPatchHop + tempocnn::kPatchFrames) {
    const int off = (_nextPatch * tempocnn::kPatchHop - _melBase) * tempocnn::kBands;
    const float spread = tempocnn::patchInput(&_mel[(size_t)off], &_patch[0]);
    _nextPatch++;
    // A patch with no signal at all does not vote. The network answers one
    // anyway - every patch gets a distribution, silence included - but that
    // answer measures nothing, so counting it would let a silent passage, or a
    // silent track, carry a tempo.
    if (spread == 0.0f) {
      _silentPatches++;
    }
    else {
      _net.predict(&_patch[0], &_probs[0]);
      int best = 0;
      for (int o = 1; o < tempocnn::kClasses; o++) if (_probs[(size_t)o] > _probs[(size_t)best]) best = o;
      _local.push_back(best + tempocnn::kBpmOffset);
      _localProbs.push_back(_probs[(size_t)best]);
      // the whole distribution, added up: the tempo and its octave relatives are read from it
      for (int o = 0; o < tempocnn::kClasses; o++) _sum[(size_t)o] += (double)_probs[(size_t)o];
    }

    // frames no later patch can need
    const int keepFrom = _nextPatch * tempocnn::kPatchHop;
    if (keepFrom > _melBase) {
      _mel.erase(_mel.begin(), _mel.begin() + (size_t)(keepFrom - _melBase) * tempocnn::kBands);
      _melFrames -= keepFrom - _melBase;
      _melBase = keepFrom;
    }
  }
}


void TempoCNNNative::finish(Real& globalTempo, Real& agreement,
                            vector<Real>& localTempo, vector<Real>& localTempoProbs) {
  localTempo.resize(_local.size());
  for (size_t i = 0; i < _local.size(); i++) localTempo[i] = (Real)_local[i];
  localTempoProbs = _localProbs;

  double share = 0.0;
  const int winner = _local.empty() ? 0 : tempocnn::strongest(&_sum[0], _local, share);
  globalTempo = _local.empty() ? (Real)0.0 : (Real)winner;
  agreement = (Real)share;
}


bool TempoCNNNative::relative(double mult, Real& tempo, Real& strength) const {
  tempo = (Real)0.0;
  strength = (Real)0.0;
  if (_local.empty()) return false;
  double share = 0.0, s = 0.0;
  int bpm = 0;
  const int winner = tempocnn::strongest(&_sum[0], _local, share);
  if (!tempocnn::relative(&_sum[0], winner, mult, bpm, s)) return false;
  tempo = (Real)bpm;
  strength = (Real)s;
  return true;
}


void TempoCNNNative::compute() {
  const vector<Real>& signal = _signal.get();
  reset();

  const long long n = (long long)signal.size();
  if (n > 0) {
    vector<Real> frame((size_t)tempocnn::kFrameSize);
    for (int start = -(tempocnn::kFrameSize + 1) / 2; (long long)start < n; start += tempocnn::kHopSize) {
      for (int i = 0; i < tempocnn::kFrameSize; i++) {
        const long long s = (long long)start + i;
        frame[(size_t)i] = (s >= 0 && s < n) ? signal[(size_t)s] : (Real)0.0;
      }
      pushFrame(frame);
      if (isLastFrame(start, n)) break;
    }
  }

  finish(_globalTempo.get(), _agreement.get(), _localTempo.get(), _localTempoProbs.get());
  relative(0.5, _halfTempo.get(), _halfStrength.get());
  relative(2.0, _doubleTempo.get(), _doubleStrength.get());
}

} // namespace standard
} // namespace essentia


namespace essentia {
namespace streaming {

const char* TempoCNNNative::name = standard::TempoCNNNative::name;
const char* TempoCNNNative::category = standard::TempoCNNNative::category;
const char* TempoCNNNative::description = standard::TempoCNNNative::description;


TempoCNNNative::TempoCNNNative() : _algo(0), _base(0), _total(0), _nextStart(0), _done(false) {

  standard::Algorithm* algo = standard::AlgorithmFactory::create("TempoCNNNative");
  _algo = dynamic_cast<standard::TempoCNNNative*>(algo);
  if (!_algo) {
    delete algo;
    throw EssentiaException("TempoCNNNative: the factory's standard TempoCNNNative is not standard::TempoCNNNative");
  }

  declareInputStream(_signal, "signal", "the input audio signal, mono, sampled at 11025 Hz");
  declareOutputResult(_globalTempo, "globalTempo", "the tempo most patches chose [bpm]");
  declareOutputResult(_agreement, "agreement", "the share of patches that chose it [0,1]");
  declareOutputResult(_halfTempo, "halfTempo", "the strongest tempo within 4% of half the global tempo [bpm]");
  declareOutputResult(_halfStrength, "halfStrength", "its evidence divided by the global tempo's own");
  declareOutputResult(_doubleTempo, "doubleTempo", "the strongest tempo within 4% of double the global tempo [bpm]");
  declareOutputResult(_doubleStrength, "doubleStrength", "its evidence divided by the global tempo's own");
  reset();
}


TempoCNNNative::~TempoCNNNative() {
  delete _algo;
}


void TempoCNNNative::configure() {
  // through the base: standard::TempoCNNNative's own configure() hides the name/value overloads
  standard::Algorithm* base = _algo;
  base->configure(INHERIT("model"));
  reset();
}


void TempoCNNNative::reset() {
  Algorithm::reset();
  AccumulatorAlgorithm::reset();
  if (_algo) _algo->reset();
  _pending.clear();
  _base = 0;
  _total = 0;
  _nextStart = -(tempocnn::kFrameSize + 1) / 2;
  _done = false;
  _frame.assign((size_t)tempocnn::kFrameSize, (Real)0.0);
}


void TempoCNNNative::emitFrame(bool atEnd) {
  for (int i = 0; i < tempocnn::kFrameSize; i++) {
    const long long s = (long long)_nextStart + i;
    // outside the audio: zeros, as FrameCutter pads. s < _base cannot happen -
    // samples are only dropped once no frame can reach back to them.
    _frame[(size_t)i] = (s >= 0 && s < _total && s >= _base) ? _pending[(size_t)(s - _base)] : (Real)0.0;
  }
  _algo->pushFrame(_frame);

  if (atEnd && standard::TempoCNNNative::isLastFrame(_nextStart, _total)) _done = true;
  _nextStart += tempocnn::kHopSize;

  // Discard the samples no later frame can reach back to. The next frame's
  // start is where that line is - but at the final PADDED frame it lies PAST
  // the end of the audio, and only _total samples were ever buffered, so the
  // line has to be clamped to what is actually held. Without the clamp the
  // erase was handed an end iterator past end() for every length that is not a
  // whole number of hops: undefined behaviour that nothing reported, because
  // the vector was never read again and no byte outside it was touched.
  long long keep = _nextStart > 0 ? (long long)_nextStart : 0;
  if (keep > _total) keep = _total;
  if (keep > _base) {
    _pending.erase(_pending.begin(), _pending.begin() + (size_t)(keep - _base));
    _base = keep;
  }
}


void TempoCNNNative::consume() {
  const vector<Real>& signal = *((const vector<Real>*)_signal.getTokens());

  _pending.insert(_pending.end(), signal.begin(), signal.end());
  _total += (long long)signal.size();

  // only frames the end of the stream cannot change: every sample of them is in
  // hand, so they need no padding and can never be the last frame
  while (!_done && (long long)_nextStart + tempocnn::kFrameSize <= _total) emitFrame(false);
}


void TempoCNNNative::finalProduce() {
  // the tail, now that the length is known (nothing at all for an empty stream,
  // as FrameCutter returns no frame for an empty buffer)
  while (!_done && _total > 0 && (long long)_nextStart < _total) emitFrame(true);

  Real globalTempo = 0.0, agreement = 0.0;
  vector<Real> local, probs;
  _algo->finish(globalTempo, agreement, local, probs);

  // Nothing to say, so nothing is pushed and the pool keys are simply absent:
  // the audio was shorter than one patch, or no patch carried any signal. A
  // zero would be read as a measurement; an absent key cannot be.
  if (local.empty()) {
    E_INFO("TempoCNNNative: no patch to vote on (" << _algo->patchesRun() << " patch(es), "
           << _algo->silentPatches() << " without signal): reporting no tempo");
    return;
  }

  _globalTempo.push(globalTempo);
  _agreement.push(agreement);

  // The octave relatives, each pushed only when there is one: a relative off the
  // 30-285 scale (double of 150, half of 50) leaves its two keys absent, on the
  // same rule as the tempo itself - a zero would be read as a measurement.
  Real tempo = 0.0, strength = 0.0;
  if (_algo->relative(0.5, tempo, strength)) {
    _halfTempo.push(tempo);
    _halfStrength.push(strength);
  }
  if (_algo->relative(2.0, tempo, strength)) {
    _doubleTempo.push(tempo);
    _doubleStrength.push(strength);
  }
}

} // namespace streaming
} // namespace essentia

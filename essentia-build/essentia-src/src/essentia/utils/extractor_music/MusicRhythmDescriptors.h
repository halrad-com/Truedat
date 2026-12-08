/*
 * Copyright (C) 2006-2021  Music Technology Group - Universitat Pompeu Fabra
 *
 * This file is part of Essentia
 *
 * Essentia is free software: you can redistribute it and/or modify it under
 * the terms of the GNU Affero General Public License as published by the Free
 * Software Foundation (FSF), either version 3 of the License, or (at your
 * option) any later version.
 *
 * This program is distributed in the hope that it will be useful, but WITHOUT
 * ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
 * FOR A PARTICULAR PURPOSE.  See the GNU General Public License for more
 * details.
 *
 * You should have received a copy of the Affero GNU General Public License
 * version 3 along with this program.  If not, see http://www.gnu.org/licenses/
 */

#ifndef MUSIC_RHYTHM_DESCRIPTORS_H
#define MUSIC_RHYTHM_DESCRIPTORS_H

#include "MusicDescriptorsSet.h"

using namespace std;
using namespace essentia;
using namespace essentia::streaming;

class MusicRhythmDescriptors : public MusicDescriptorSet {

 public:

 	static const string nameSpace;  

  MusicRhythmDescriptors(Pool& options) {
    this->options = options;
  }
  ~MusicRhythmDescriptors();

 	void createNetwork(SourceBase& source, Pool& pool);
	void createNetworkBeatsLoudness(SourceBase& source, Pool& pool);

  // x9: TempoCNN's tempo, beside rhythm.bpm. The source must be MONO at
  // 11025 Hz - the model's own rate, resampled from the file in one step the
  // way Essentia's own MonoLoader(sampleRate=11025) does, not from the
  // analysis signal, which EasyLoader has replay-gained and CLIPPED (Scale
  // clips at 1.0 by default, and clipping is not a change the per-patch
  // standardization cancels the way a plain gain is).
  void createNetworkTempoCNN(SourceBase& source, Pool& pool);
};

 #endif
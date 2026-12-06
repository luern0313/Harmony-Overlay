#import <Foundation/Foundation.h>
#import <CoreAudio/CoreAudio.h>
#import <CoreAudio/AudioHardwareTapping.h>
#import <CoreAudio/CATapDescription.h>
#import <AudioToolbox/AudioToolbox.h>
#include <math.h>
#include <stdbool.h>
#include <stdlib.h>

typedef void (*SampleHandler)(const float *, int, int, int);

typedef struct {
    AudioObjectID tap;
    AudioDeviceID device;
    AudioDeviceIOProcID io;
    SampleHandler callback;
    int rate;
    SInt64 previousEnd;
    bool clockValid;
    bool running;
    float *mono;
} TapState;

enum { MaxMixedFrames = 32768 };

static OSStatus on_audio(AudioObjectID device, const AudioTimeStamp *now,
                         const AudioBufferList *input, const AudioTimeStamp *inputTime,
                         AudioBufferList *output, const AudioTimeStamp *outputTime, void *context)
{
    TapState *state = context;
    if (!input || input->mNumberBuffers == 0) return noErr;
    const AudioBuffer *buffer = &input->mBuffers[0];
    int channels = (int)buffer->mNumberChannels;
    if (!buffer->mData || channels < 1) return noErr;
    int frames = (int)(buffer->mDataByteSize / (sizeof(float) * channels));
    if (frames <= 0) return noErr;
    const float *samples = buffer->mData;
    if (channels > 1)
    {
        if (frames > MaxMixedFrames) return noErr;
        for (int i = 0; i < frames; ++i)
            state->mono[i] = (samples[i * channels] + samples[i * channels + 1]) * 0.5f;
        samples = state->mono;
    }
    int discontinuity = 0;
    if (inputTime && (inputTime->mFlags & kAudioTimeStampSampleTimeValid))
    {
        SInt64 start = (SInt64)inputTime->mSampleTime;
        discontinuity = state->clockValid && llabs(start - state->previousEnd) > 1;
        state->clockValid = true;
        state->previousEnd = start + frames;
    }
    state->callback(samples, frames, state->rate, discontinuity);
    return noErr;
}

__attribute__((visibility("default")))
void harmony_audio_stop(void *handle)
{
    TapState *state = handle;
    if (!state) return;
    if (state->running) AudioDeviceStop(state->device, state->io);
    if (state->io) AudioDeviceDestroyIOProcID(state->device, state->io);
    if (state->device) AudioHardwareDestroyAggregateDevice(state->device);
    if (state->tap) AudioHardwareDestroyProcessTap(state->tap);
    free(state->mono);
    free(state);
}

__attribute__((visibility("default")))
int harmony_audio_start(SampleHandler callback, void **handle)
{
    if (!handle || !callback) return -1;
    *handle = NULL;
    @autoreleasepool {
        TapState *state = calloc(1, sizeof(*state));
        if (!state) return -2;
        state->callback = callback;
        state->mono = calloc(MaxMixedFrames, sizeof(float));
        if (!state->mono) { harmony_audio_stop(state); return -2; }

        CATapDescription *description = [[CATapDescription alloc] initMonoGlobalTapButExcludeProcesses:@[]];
        description.name = @"Harmony Overlay System Audio";
        description.privateTap = YES;
        description.muteBehavior = CATapUnmuted;
        OSStatus status = AudioHardwareCreateProcessTap(description, &state->tap);
        if (status == noErr)
        {
            AudioObjectPropertyAddress address = {
                kAudioTapPropertyFormat, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain
            };
            AudioStreamBasicDescription format = {0};
            UInt32 size = sizeof(format);
            status = AudioObjectGetPropertyData(state->tap, &address, 0, NULL, &size, &format);
            if (status == noErr && (format.mFormatID != kAudioFormatLinearPCM ||
                !(format.mFormatFlags & kAudioFormatFlagIsFloat) || format.mBitsPerChannel != 32 ||
                !isfinite(format.mSampleRate) || format.mSampleRate < 8000 || format.mSampleRate > 384000))
                status = -3;
            state->rate = (int)lround(format.mSampleRate);
        }
        if (status == noErr)
        {
            NSDictionary *settings = @{
                @kAudioAggregateDeviceNameKey: @"Harmony Overlay Tap",
                @kAudioAggregateDeviceUIDKey: [NSUUID UUID].UUIDString,
                @kAudioAggregateDeviceIsPrivateKey: @YES,
                @kAudioAggregateDeviceTapListKey: @[@{
                    @kAudioSubTapUIDKey: description.UUID.UUIDString,
                    @kAudioSubTapDriftCompensationKey: @YES
                }],
                @kAudioAggregateDeviceTapAutoStartKey: @YES
            };
            status = AudioHardwareCreateAggregateDevice((__bridge CFDictionaryRef)settings, &state->device);
        }
        if (status == noErr)
            status = AudioDeviceCreateIOProcID(state->device, on_audio, state, &state->io);
        if (status == noErr)
        {
            status = AudioDeviceStart(state->device, state->io);
            state->running = (status == noErr);
        }
        if (status != noErr) { harmony_audio_stop(state); return status; }
        *handle = state;
    }
    return noErr;
}

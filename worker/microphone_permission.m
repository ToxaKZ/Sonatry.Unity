#import <AVFoundation/AVFoundation.h>

int SonatryMicrophoneAuthorization(void) {
    return (int)[AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeAudio];
}

void SonatryRequestMicrophoneAccess(void) {
    [AVCaptureDevice requestAccessForMediaType:AVMediaTypeAudio completionHandler:^(BOOL granted) {
        (void)granted;
    }];
}

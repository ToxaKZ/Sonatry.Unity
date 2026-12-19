use serde_json::{Value, json};
use sonatry_core::{
    AudioFrame, CoreError, CoreResult, Engine, ModuleRegistry, SessionRequest, SessionState,
};
use std::{
    io::{self, BufRead, Write},
    path::Path,
    process::ExitCode,
    sync::Arc,
    time::Duration,
};

const RATE: usize = 16_000;
const MAX_SECONDS: usize = 20;
const TRACK: &str = "microphone";

#[tokio::main(worker_threads = 2)]
async fn main() -> ExitCode {
    let mut output = io::stdout().lock();
    let model = std::env::args_os()
        .nth(1)
        .or_else(|| std::env::var_os("SONATRY_WORKER_MODEL"));
    let result = match model {
        Some(model) => serve(Path::new(&model), &mut output).await,
        None => {
            Err(CoreError::new("model_missing", "Set the local Parakeet model directory.").into())
        }
    };
    if let Err(error) = result {
        let _ = write_response(&mut output, error_response(error.as_ref()));
        return ExitCode::FAILURE;
    }
    ExitCode::SUCCESS
}

async fn serve(model: &Path, output: &mut impl Write) -> Result<(), Box<dyn std::error::Error>> {
    let model = model
        .canonicalize()
        .map_err(|error| CoreError::new("model_missing", error.to_string()))?;
    let sherpa = std::env::current_exe()?.with_file_name(format!(
        "{}sherpa-onnx-c-api{}",
        std::env::consts::DLL_PREFIX,
        std::env::consts::DLL_SUFFIX,
    ));
    let mut registry = ModuleRegistry::default();
    registry.register(Arc::new(sonatry_audio_wav::PcmFactory))?;
    registry.register(Arc::new(sonatry_segmentation_fixed::FixedFactory))?;
    registry.register(Arc::new(sonatry_asr_parakeet::ParakeetFactory::default()))?;
    let engine = Engine::new(
        registry,
        serde_json::from_value(json!({
            "plugins": {
                "pcm": {"type": "pcm"},
                "fixed": {"type": "fixed"},
                "parakeet": {
                    "type": "parakeet",
                    "settings": {
                        "encoderPath": model.join("encoder.int8.onnx"),
                        "decoderPath": model.join("decoder.int8.onnx"),
                        "joinerPath": model.join("joiner.int8.onnx"),
                        "tokensPath": model.join("tokens.txt"),
                        "libraryPath": sherpa,
                        "threads": 4
                    }
                }
            }
        }))?,
    )?;
    let result = process_requests(&engine, output).await;
    engine.close().await;
    result
}

async fn process_requests(
    engine: &Arc<Engine>,
    output: &mut impl Write,
) -> Result<(), Box<dyn std::error::Error>> {
    let request: SessionRequest = serde_json::from_value(json!({
        "title": "Sonatry Unity",
        "profile": {
            "id": "unity",
            "recognizerId": "parakeet",
            "segmenterId": "fixed",
            "language": "ru",
            "chunkSeconds": MAX_SECONDS,
            "pipeline": {
                "nodes": [
                    {"id": "source", "moduleId": "$source"},
                    {"id": "window", "moduleId": "fixed"},
                    {"id": "asr", "moduleId": "parakeet"}
                ],
                "connections": [
                    {"fromNode": "source", "fromPort": "audio.frame", "toNode": "window", "toPort": "audio.frame"},
                    {"fromNode": "window", "fromPort": "speech.segment", "toNode": "asr", "toPort": "speech.segment"}
                ],
                "outputs": [{"nodeId": "asr", "port": "transcript.segment", "name": "transcript"}]
            }
        },
        "tracks": [{"id": TRACK, "sourceId": "pcm"}]
    }))?;

    // Prepare the actual model before advertising readiness; discard the warmup result.
    recognize(engine, request.clone(), vec![0.0; RATE / 2]).await?;
    write_response(output, json!({"kind": "ready", "language": "ru"}))?;
    let mut input = io::stdin().lock();
    while let Some(samples) = read_audio(&mut input)? {
        let response = match recognize(engine, request.clone(), samples).await {
            Ok(text) => json!({"kind": "final", "text": text, "language": "ru"}),
            Err(error) => error_response(&error),
        };
        write_response(output, response)?;
    }
    Ok(())
}

async fn recognize(
    engine: &Arc<Engine>,
    request: SessionRequest,
    samples: Vec<f32>,
) -> CoreResult<String> {
    let session = engine.create_session(request)?;
    let result = async {
        session.start()?;
        tokio::time::timeout(Duration::from_secs(2), async {
            loop {
                let status = session.snapshot();
                match status.state {
                    SessionState::Running => break Ok(()),
                    SessionState::Created | SessionState::Starting => {
                        tokio::time::sleep(Duration::from_millis(2)).await;
                    }
                    _ => {
                        break Err(status.failure.unwrap_or_else(|| {
                            CoreError::new("audio_start_failed", "The PCM session did not start.")
                        }));
                    }
                }
            }
        })
        .await
        .map_err(|_| CoreError::new("audio_start_timeout", "The PCM session did not start."))??;
        session
            .write_audio(
                TRACK,
                AudioFrame {
                    start_sample: 0,
                    sample_rate: RATE as u32,
                    channels: 1,
                    samples: Arc::new(samples),
                },
            )
            .await?;
        session.complete_input(TRACK)?;
        session.wait().await;
        if let Some(failure) = session.snapshot().failure {
            return Err(failure);
        }
        let transcript = session.transcript();
        Ok(transcript
            .iter()
            .filter(|segment| segment.is_final)
            .map(|segment| segment.text.trim())
            .collect::<Vec<_>>()
            .join(" "))
    }
    .await;
    engine.close_session(session.id()).await?;
    result
}

fn read_audio(input: &mut impl BufRead) -> io::Result<Option<Vec<f32>>> {
    if input.fill_buf()?.is_empty() {
        return Ok(None);
    }
    let mut length = [0; 4];
    input.read_exact(&mut length)?;
    let count = u32::from_le_bytes(length) as usize;
    if !(1..=RATE * MAX_SECONDS).contains(&count) {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Invalid PCM length.",
        ));
    }
    let mut pcm = vec![0; count * 2];
    input.read_exact(&mut pcm)?;
    Ok(Some(
        pcm.as_chunks::<2>()
            .0
            .iter()
            .map(|&sample| f32::from(i16::from_le_bytes(sample)) / 32768.0)
            .collect(),
    ))
}

fn write_response(output: &mut impl Write, response: Value) -> io::Result<()> {
    serde_json::to_writer(&mut *output, &response)?;
    output.write_all(b"\n")?;
    output.flush()
}

fn error_response(error: &(dyn std::error::Error + 'static)) -> Value {
    let code = error
        .downcast_ref::<CoreError>()
        .map_or("speech_worker_failed", |error| error.code.as_str());
    json!({"kind": "error", "code": code, "message": error.to_string()})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_signed_pcm_and_rejects_oversized_frames() {
        let valid = [2, 0, 0, 0, 0, 128, 0, 64];
        assert_eq!(
            read_audio(&mut valid.as_slice()).unwrap(),
            Some(vec![-1.0, 0.5])
        );
        let invalid = u32::MAX.to_le_bytes();
        assert_eq!(
            read_audio(&mut invalid.as_slice()).unwrap_err().kind(),
            io::ErrorKind::InvalidData
        );
    }

    #[test]
    fn end_of_stream_requires_a_complete_frame() {
        assert_eq!(read_audio(&mut &[][..]).unwrap(), None);
        for mut data in [&[1, 0][..], &[1, 0, 0, 0, 0][..]] {
            assert_eq!(
                read_audio(&mut data).unwrap_err().kind(),
                io::ErrorKind::UnexpectedEof
            );
        }
    }
}

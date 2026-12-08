import React from "react";
import { Button, Tooltip } from "cs2/ui";
import { cancelUndo, stopUndo, undoLastDelete } from "./bindings";
import { hslToRgbaCss, renderRichTooltip } from "./undo-ui";
import { focusDisabledKey } from "./focus";
import styles from "./undo-progress-banner.module.scss";

interface ParticleSpec {
    xPct: number;
    yBase: number;
    vx: number;
    wavePhase: number;
    waveSpeed: number;
    waveAmp: number;
    twinklePhase: number;
    twinkleSpeed: number;
    sizeRem: number;
    hueOffset: number;
}

const FILL_PARTICLE_COUNT = 14;
const TRACK_PARTICLE_COUNT = 6;

function createParticleSpecs(count: number, minSize: number, maxSize: number, minSpeed: number, maxSpeed: number): ParticleSpec[] {
    const list: ParticleSpec[] = [];
    for (let i = 0; i < count; i++) {
        list.push({
            xPct: ((i + Math.random() * 0.85) / count) * 100,
            yBase: 22 + Math.random() * 56,
            vx: minSpeed + Math.random() * (maxSpeed - minSpeed),
            wavePhase: Math.random() * Math.PI * 2,
            waveSpeed: 0.10 + Math.random() * 0.14,
            waveAmp: 8 + Math.random() * 14,
            twinklePhase: Math.random() * Math.PI * 2,
            twinkleSpeed: 0.14 + Math.random() * 0.18,
            sizeRem: minSize + Math.random() * (maxSize - minSize),
            hueOffset: (i * (360 / count) + Math.random() * 30) % 360,
        });
    }
    return list;
}

export function UndoProgressBanner(props: {
    restoredCount: number;
    skippedCount: number;
    totalCount: number;
    undoFx: boolean;
    t: (id: string, fallback: string) => string;
}): JSX.Element {
    const { restoredCount, skippedCount, totalCount, undoFx, t } = props;
    const safeTotal = totalCount > 0 ? totalCount : 1;
    const processedCount = restoredCount + skippedCount;
    const pct = Math.min(100, Math.max(0, Math.round((processedCount / safeTotal) * 100)));

    // Flowing rainbow gradient + sweeping light beam + streaming glowing particles via DOM refs (zero React re-renders).
    const trackRef = React.useRef<HTMLDivElement | null>(null);
    const fillRef = React.useRef<HTMLDivElement | null>(null);
    const flowRef = React.useRef<HTMLDivElement | null>(null);
    const tipRef = React.useRef<HTMLDivElement | null>(null);
    const particleRefs = React.useRef<(HTMLDivElement | null)[]>([]);
    const trackParticleRefs = React.useRef<(HTMLDivElement | null)[]>([]);
    const fxStateRef = React.useRef<{
        huePhase: number;
        flowPos: number;
        particles: ParticleSpec[];
        trackParticles: ParticleSpec[];
    } | null>(null);

    if (!fxStateRef.current) {
        fxStateRef.current = {
            huePhase: Math.random() * 360,
            flowPos: -42,
            particles: createParticleSpecs(FILL_PARTICLE_COUNT, 2.6, 5.2, 1.0, 2.3),
            trackParticles: createParticleSpecs(TRACK_PARTICLE_COUNT, 2.0, 3.6, 0.45, 1.05),
        };
    }

    React.useEffect(() => {
        const trackEl = trackRef.current;
        const fillEl = fillRef.current;
        const flowEl = flowRef.current;
        const tipEl = tipRef.current;
        if (!undoFx) {
            if (trackEl) {
                trackEl.style.borderColor = "";
                trackEl.style.boxShadow = "";
            }
            if (fillEl) {
                fillEl.style.backgroundImage = "";
                fillEl.style.boxShadow = "";
            }
            if (flowEl) {
                flowEl.style.left = "";
            }
            if (tipEl) {
                tipEl.style.boxShadow = "";
                tipEl.style.opacity = "";
            }
            return;
        }

        const applyFrame = () => {
            const st = fxStateRef.current!;
            const base = st.huePhase;
            const h0 = base % 360;
            const h1 = (base + 60) % 360;
            const h2 = (base + 120) % 360;
            const h3 = (base + 180) % 360;
            const h4 = (base + 240) % 360;
            const h5 = (base + 300) % 360;

            if (fillEl) {
                fillEl.style.backgroundImage = `linear-gradient(90deg, ${hslToRgbaCss(h0, 96, 64)} 0%, ${hslToRgbaCss(h1, 95, 64)} 20%, ${hslToRgbaCss(h2, 92, 62)} 40%, ${hslToRgbaCss(h3, 96, 65)} 60%, ${hslToRgbaCss(h4, 95, 66)} 80%, ${hslToRgbaCss(h5, 96, 64)} 100%)`;
                fillEl.style.boxShadow = `0 0 16rem ${hslToRgbaCss(h2, 95, 66, 0.80)}, 0 0 8rem ${hslToRgbaCss(h4, 95, 70, 0.65)}`;
            }
            if (trackEl) {
                trackEl.style.borderColor = hslToRgbaCss(h1, 90, 74, 0.78);
                trackEl.style.boxShadow = `inset 0 2rem 5rem rgba(0, 0, 0, 0.60), 0 0 14rem ${hslToRgbaCss(h3, 90, 68, 0.44)}`;
            }
            if (flowEl) {
                flowEl.style.left = `${st.flowPos.toFixed(2)}%`;
            }
            if (tipEl) {
                const flarePulse = 0.72 + 0.28 * Math.sin((base * Math.PI) / 45);
                tipEl.style.opacity = flarePulse.toFixed(3);
                tipEl.style.boxShadow = `0 0 10rem rgba(255, 255, 255, 0.95), 0 0 18rem ${hslToRgbaCss(h4, 98, 72, 0.92)}`;
            }

            for (let i = 0; i < st.particles.length; i++) {
                const el = particleRefs.current[i];
                if (!el) continue;
                const p = st.particles[i];
                const y = Math.max(12, Math.min(86, p.yBase + Math.sin(p.wavePhase) * p.waveAmp));
                const twinkle = 0.42 + 0.58 * (0.5 + 0.5 * Math.sin(p.twinklePhase));
                const ph = (base + p.hueOffset) % 360;
                const sz = (p.sizeRem * (0.82 + 0.36 * twinkle)).toFixed(2);
                el.style.left = `${p.xPct.toFixed(2)}%`;
                el.style.top = `${y.toFixed(2)}%`;
                el.style.width = `${sz}rem`;
                el.style.height = `${sz}rem`;
                el.style.opacity = twinkle.toFixed(3);
                el.style.backgroundColor = hslToRgbaCss(ph, 100, 84, 0.96);
                el.style.boxShadow = `0 0 7rem ${hslToRgbaCss(ph, 98, 70, 0.95)}, 0 0 2.5rem rgba(255, 255, 255, 0.92)`;
            }

            for (let i = 0; i < st.trackParticles.length; i++) {
                const el = trackParticleRefs.current[i];
                if (!el) continue;
                const p = st.trackParticles[i];
                const y = Math.max(15, Math.min(84, p.yBase + Math.sin(p.wavePhase) * (p.waveAmp * 0.7)));
                const twinkle = 0.18 + 0.36 * (0.5 + 0.5 * Math.sin(p.twinklePhase));
                const ph = (base + p.hueOffset) % 360;
                const sz = p.sizeRem.toFixed(2);
                el.style.left = `${p.xPct.toFixed(2)}%`;
                el.style.top = `${y.toFixed(2)}%`;
                el.style.width = `${sz}rem`;
                el.style.height = `${sz}rem`;
                el.style.opacity = twinkle.toFixed(3);
                el.style.backgroundColor = hslToRgbaCss(ph, 96, 78, 0.85);
                el.style.boxShadow = `0 0 5rem ${hslToRgbaCss(ph, 96, 68, 0.72)}`;
            }
        };

        applyFrame();
        const timer = window.setInterval(() => {
            const st = fxStateRef.current!;
            st.huePhase = (st.huePhase + 3.0) % 360;
            st.flowPos += 2.6;
            if (st.flowPos > 116) st.flowPos = -44;

            for (let i = 0; i < st.particles.length; i++) {
                const p = st.particles[i];
                p.xPct += p.vx;
                if (p.xPct > 104) {
                    p.xPct = -5;
                    p.yBase = 20 + Math.random() * 60;
                }
                p.wavePhase += p.waveSpeed;
                p.twinklePhase += p.twinkleSpeed;
            }
            for (let i = 0; i < st.trackParticles.length; i++) {
                const p = st.trackParticles[i];
                p.xPct += p.vx;
                if (p.xPct > 103) {
                    p.xPct = -4;
                    p.yBase = 20 + Math.random() * 60;
                }
                p.wavePhase += p.waveSpeed;
                p.twinklePhase += p.twinkleSpeed;
            }
            applyFrame();
        }, 40);
        return () => window.clearInterval(timer);
    }, [undoFx]);

    const fillWidthStyle: React.CSSProperties = {
        width: `${pct}%`,
        minWidth: pct > 0 ? "18rem" : "0",
    };

    return (
        <div className={styles.undoProgressBox}>
            <div className={styles.undoProgressTop}>
                <div className={styles.summaryLeft}>
                    <span className={styles.undoProgressLabel}>
                        {t("UndoLastAction.UndoProgressLabel", "Creation requests submitted")}: {restoredCount}/{totalCount}
                    </span>
                    <span className={styles.undoProgressPct}>{pct}%</span>
                </div>
                <div className={styles.undoProgressActions}>
                    <Button
                        variant="flat"
                        focusKey={focusDisabledKey}
                        className={styles.undoPauseBtn}
                        onSelect={cancelUndo}
                    >
                        {t("UndoLastAction.UndoPauseBtn", "Pause")}
                    </Button>
                    <Button
                        variant="flat"
                        focusKey={focusDisabledKey}
                        className={styles.undoStopBtn}
                        onSelect={stopUndo}
                    >
                        {t("UndoLastAction.UndoStopBtn", "Stop")}
                    </Button>
                </div>
            </div>
            {skippedCount > 0 && (
                <div className={styles.undoSkippedNote}>
                    {t("UndoLastAction.UndoSkippedLabel", "Skipped")}: {skippedCount} ({processedCount}/{totalCount})
                </div>
            )}
            <div
                ref={trackRef}
                className={undoFx ? styles.undoProgressTrack : styles.undoProgressTrackPlain}
            >
                {undoFx &&
                    fxStateRef.current.trackParticles.map((_, idx) => (
                        <div
                            key={`tp-${idx}`}
                            ref={(el) => {
                                trackParticleRefs.current[idx] = el;
                            }}
                            className={styles.undoProgressTrackParticle}
                        />
                    ))}
                <div
                    ref={fillRef}
                    className={undoFx ? styles.undoProgressFill : styles.undoProgressFillPlain}
                    style={fillWidthStyle}
                >
                    {pct > 0 && <div className={styles.undoProgressSheen} />}
                    {undoFx && pct > 0 && (
                        <React.Fragment>
                            <div ref={flowRef} className={styles.undoProgressFlowBeam} />
                            {fxStateRef.current.particles.map((_, idx) => (
                                <div
                                    key={`fp-${idx}`}
                                    ref={(el) => {
                                        particleRefs.current[idx] = el;
                                    }}
                                    className={styles.undoProgressParticle}
                                />
                            ))}
                            <div ref={tipRef} className={styles.undoProgressTipFlare} />
                        </React.Fragment>
                    )}
                </div>
            </div>
        </div>
    );
}

// Extension DataMosher de window.dataGlitch (défini par DataGlitchCore.Ui,
// chargé avant ce script — voir son commentaire "À FOURNIR"). Fournit ici :
// render() (timeline de frames), toggle()/swap()/reset() (pas de lecture
// continue en v1 : toggle() ne fait rien, swap() inverse juste l'ordre visuel
// des deux écrans), et les images avant/après (setImage/clearImage, sur le
// même principe que setAudio côté DataBender — Blob URL depuis un flux .NET).
Object.assign(window.dataGlitch, {
    _frameCount: 0,
    _imageUrls: {},

    // ---------- À FOURNIR ----------

    render(payload) {
        this._last = payload;
        this._view = payload.view;
        this._frameCount = payload.frames.count;
        this._playPos = this._frameCount > 0 ? (payload.frames.current + 0.5) / this._frameCount : 0;
        this._drawTimeline(payload.frames);
        this._drawOverview();
        this._renderPlayheads(['timeline']);
    },

    // Barre d'espace = pause/reprise du clip en cours, s'il y en a un — ne
    // distingue pas les pistes (_kind ignoré) : Original et Moshé jouent
    // toujours ensemble, jamais l'un sans l'autre (voir togglePlayback).
    toggle(_kind) {
        if (!this._pb) return;
        if (this._pb.playing) this._pausePlayback();
        else this._resumePlayback();
    },

    swap() {
        const lanes = document.getElementById('dmLanes');
        if (lanes) lanes.classList.toggle('swapped');
    },

    reset() {
        this._stopPlaybackLoop();
        this._pb = null;
        for (const kind of Object.keys(this._imageUrls)) this._revokeImage(kind);
        this._playPos = 0;
        this._renderPlayheads(['timeline']);
    },

    seekFraction(frac) {
        if (!this._frameCount || !this._dotnet) return;
        const idx = Math.min(this._frameCount - 1, Math.max(0, Math.round(frac * this._frameCount - 0.5)));
        this._dotnet.invokeMethodAsync('OnFrameClicked', this._snapToKeyframe(frac, idx));
    },

    /// Sur une timeline dense (moins d'un pixel par frame : ~0,5 px pour 1800
    /// frames), _drawTimeline élargit chaque tic à 1 px minimum — le trait
    /// ambre d'une I-frame déborde donc sur la colonne de la P-frame qui la
    /// suit. Convertir le clic en frame par la seule fraction retombait alors
    /// sur cette P-frame environ une fois sur deux, même en visant pile le
    /// trait : rien n'était supprimé. On teste le clic contre le trait TEL
    /// QU'IL EST DESSINÉ (± un demi-pixel d'anticrénelage) ; dès que les
    /// frames font plus d'un pixel, le trait et la colonne coïncident et ce
    /// test ne change plus rien.
    _snapToKeyframe(frac, idx) {
        const ticks = this._last && this._last.frames.ticks;
        const canvas = document.getElementById('timelineCanvas');
        if (!ticks || !canvas || !ticks[idx] || ticks[idx].isKeyframe) return idx;
        const w = canvas.clientWidth;
        const n = ticks.length;
        if (w <= 0) return idx;

        const frameW = w / (this._span() * n); // largeur d'une frame, en px
        const clickX = this._toView(frac) * w;
        const slack = 0.5;
        const reach = Math.ceil((1 + slack) / frameW) + 1;
        let best = idx, bestDist = Infinity;
        for (let i = Math.max(0, idx - reach); i <= Math.min(n - 1, idx + reach); i++) {
            if (!ticks[i].isKeyframe) continue;
            const x0 = this._toView(i / n) * w;
            const x1 = x0 + Math.max(1, frameW);
            const d = clickX < x0 ? x0 - clickX : clickX > x1 ? clickX - x1 : 0;
            if (d <= slack && d < bestDist) { best = i; bestDist = d; }
        }
        return best;
    },

    // ---------- images avant / après ----------

    async setImage(kind, streamRef) {
        const buf = await streamRef.arrayBuffer();
        this._revokeImage(kind);
        const url = URL.createObjectURL(new Blob([buf], { type: 'image/jpeg' }));
        this._imageUrls[kind] = url;
        this._applyImage(kind);
    },

    clearImage(kind) {
        this._revokeImage(kind);
        const el = document.getElementById(kind + 'Image');
        if (el) el.removeAttribute('src');
    },

    // ---------- lecture (séquence de JPEG servie en HTTP, voir le plan §7) ----------
    //
    // État tenu ENTIÈREMENT côté JS pendant la lecture (_pb, "playback") :
    // un aller-retour .NET par frame serait intenable à 25 im/s. .NET ne
    // revoit la main qu'à la pause, via OnPlayheadMoved (voir _pausePlayback).
    // pos = indice DANS LA FENÊTRE reçue de .NET (0..mapped.length-1), à ne
    // pas confondre avec l'indice de sortie ABSOLU (pb.start + pos), celui
    // qu'utilisent les URLs du clip moshé.

    /// Appelé par Home.razor.cs (bouton "Lire") : bascule lecture/pause du
    /// clip DÉCRIT PAR "payload" — un clic pendant la lecture d'un AUTRE
    /// clip (édité entre-temps) redémarre proprement sur le nouveau plutôt
    /// que de mettre en pause l'ancien, sans état intermédiaire incohérent.
    togglePlayback(payload) {
        const same = this._pb && this._pb.moshClipId === payload.moshClipId && this._pb.start === payload.start;
        if (same && this._pb.playing) this._pausePlayback();
        else this._startPlayback(payload);
    },

    setPlaybackSpeed(speed) { if (this._pb) this._pb.speed = speed; },
    setPlaybackLoop(loop) { if (this._pb) this._pb.loop = loop; },

    _startPlayback(payload) {
        this._stopPlaybackLoop();
        this._pb = {
            sessionId: payload.sessionId,
            origClipId: payload.origClipId,
            moshClipId: payload.moshClipId,
            start: payload.start,
            end: payload.end,
            mapped: payload.mapped,
            fps: payload.fps > 0 ? payload.fps : 25,
            speed: payload.speed,
            loop: payload.loop,
            pos: 0,
            accum: 0,
            lastT: null,
            playing: true,
            raf: 0,
        };
        this._setPlayButtonState(true);
        this._applyPlaybackFrame();
        this._pb.raf = requestAnimationFrame(t => this._playbackTick(t));
    },

    _resumePlayback() {
        if (!this._pb) return;
        this._pb.playing = true;
        this._pb.lastT = null; // repart d'un delta propre, sans compter la pause écoulée
        this._setPlayButtonState(true);
        this._pb.raf = requestAnimationFrame(t => this._playbackTick(t));
    },

    /// Arrête la boucle et resynchronise .NET (le SEUL moment où la lecture
    /// notifie .NET) : _currentFrame, la timeline, et les deux images
    /// reprennent alors le chemin normal (RefreshPreviewImagesAsync),
    /// remplaçant les JPEG de lecture par les vignettes habituelles.
    _pausePlayback() {
        if (!this._pb) return;
        this._stopPlaybackLoop();
        this._pb.playing = false;
        this._setPlayButtonState(false);
        const sourceFrame = this._pb.mapped[this._pb.pos];
        if (this._dotnet) this._dotnet.invokeMethodAsync('OnPlayheadMoved', sourceFrame);
    },

    _stopPlaybackLoop() {
        if (this._pb && this._pb.raf) cancelAnimationFrame(this._pb.raf);
    },

    _playbackTick(t) {
        const pb = this._pb;
        if (!pb || !pb.playing) return;
        if (pb.lastT === null) pb.lastT = t;
        const dt = Math.min(0.25, (t - pb.lastT) / 1000); // plafonné : un onglet remis au premier plan après une longue pause ne doit pas "rattraper" en sautant des dizaines de frames d'un coup
        pb.lastT = t;
        pb.accum += dt * pb.fps * pb.speed;

        while (pb.accum >= 1) {
            pb.accum -= 1;
            pb.pos += 1;
            if (pb.pos >= pb.mapped.length) {
                if (pb.loop) {
                    pb.pos = 0;
                } else {
                    pb.pos = pb.mapped.length - 1;
                    this._applyPlaybackFrame();
                    this._pausePlayback();
                    return;
                }
            }
        }
        this._applyPlaybackFrame();
        pb.raf = requestAnimationFrame(t2 => this._playbackTick(t2));
    },

    _applyPlaybackFrame() {
        const pb = this._pb;
        if (!pb) return;
        const outputIndex = pb.start + pb.pos;
        const sourceFrame = pb.mapped[pb.pos];
        this._setImageSrc('mosh', this._playbackUrl(pb.sessionId, pb.moshClipId, 'mosh', outputIndex));
        this._setImageSrc('orig', this._playbackUrl(pb.sessionId, pb.origClipId, 'orig', sourceFrame));
        if (this._last && this._last.frames.count > 0) {
            this._playPos = (sourceFrame + 0.5) / this._last.frames.count;
            this._renderPlayheads(['timeline']);
        }
    },

    _playbackUrl(sessionId, clipId, kind, index) {
        return `/moshplay/${sessionId}/${clipId}/${kind}/${index}.jpg`;
    },

    _setImageSrc(kind, url) {
        const el = document.getElementById(kind + 'Image');
        if (el) el.src = url;
    },

    _setPlayButtonState(playing) {
        const btn = document.getElementById('dmPlayBtn');
        if (!btn) return;
        btn.textContent = playing ? 'Pause' : 'Lire';
        btn.classList.toggle('playing', playing);
    },

    /// Pas-à-pas au clavier (←/→), UNIQUEMENT en pause — pendant la lecture
    /// ce serait juste une saccade de plus au milieu du défilement normal.
    /// Passe par OnPlayheadMoved comme une pause normale : la timeline et
    /// l'écran Original doivent rester exacts à chaque pas, pas seulement à
    /// l'arrêt final.
    _stepFrame(delta) {
        const pb = this._pb;
        if (!pb || pb.playing || !this._dotnet) return;
        const newPos = Math.min(pb.mapped.length - 1, Math.max(0, pb.pos + delta));
        if (newPos === pb.pos) return;
        pb.pos = newPos;
        this._applyPlaybackFrame();
        this._dotnet.invokeMethodAsync('OnPlayheadMoved', pb.mapped[pb.pos]);
    },

    _applyImage(kind) {
        const el = document.getElementById(kind + 'Image');
        const url = this._imageUrls[kind];
        if (el && url) el.src = url;
    },

    _revokeImage(kind) {
        const url = this._imageUrls[kind];
        if (url) URL.revokeObjectURL(url);
        delete this._imageUrls[kind];
    },

    // ---------- timeline ----------

    /// Un tic par frame : gris pour une P-frame ordinaire, ambre pour une
    /// I-frame, plus large et plus clair pour une frame dupliquée, barrée en
    /// rouge pour une frame supprimée. Une frame touchée par une passe de
    /// destruction d'octets (indépendante du montage — voir le module
    /// Destruction) porte en plus un petit repère violet en haut de colonne,
    /// jamais exclusif avec les autres états. Un repère clair marque la
    /// frame courante.
    _drawTimeline(frames) {
        const p = this._prep('timelineCanvas');
        if (!p) return;
        const { ctx, w, h } = p;
        const ticks = frames.ticks;
        const n = ticks.length;
        if (n === 0) return;

        const startIdx = Math.max(0, Math.floor(this._view.start * n) - 1);
        const endIdx = Math.min(n, Math.ceil(this._view.end * n) + 1);

        // Hissés hors de la boucle : un getComputedStyle par frame serait
        // ruineux sur une timeline de plusieurs milliers de colonnes.
        const cP = scrapTheme.rgba('--scrap-trace', 0.55);            // P-frame ordinaire
        const cKey = scrapTheme.color('--scrap-trace-hot');           // I-frame
        // Dupliquée = matière AJOUTÉE, donc success (mousse) plutôt qu'un
        // cuivre plus clair : l'ancienne palette n'avait qu'une teinte, et
        // "plus clair que l'I-frame" ne se lisait pas à 1px de large.
        const cDup = scrapTheme.color('--scrap-mark-dup');
        const cDel = scrapTheme.rgba('--scrap-danger', 0.9);
        // "bent" = repère d'une passe de destruction d'octets, orthogonal à
        // l'état de montage : l'acier est la seule teinte de la charte qui
        // reste distincte du cuivre (I-frame) à 1px — l'ocre y serait
        // indiscernable.
        const cBent = scrapTheme.rgba('--scrap-mark-bent', 0.9);
        const cDelStroke = scrapTheme.rgba('--scrap-danger-text', 0.95);
        const cCur = scrapTheme.color('--scrap-screen-ink');

        for (let i = startIdx; i < endIdx; i++) {
            const t = ticks[i];
            const x0 = this._toView(i / n) * w;
            const x1 = this._toView((i + 1) / n) * w;
            if (x1 < 0 || x0 > w) continue;
            const bw = Math.max(1, x1 - x0);

            let color = cP;
            let barH = h * 0.4;
            if (t.isKeyframe) { color = cKey; barH = h * 0.7; }
            // abaissé de 0.9 à 0.8 : laisse la place au repère "bent" en haut
            // de colonne sans que les deux se chevauchent.
            if (t.edit === 'duplicated') { color = cDup; barH = h * 0.8; }
            if (t.edit === 'deleted') { color = cDel; barH = h * 0.3; }

            ctx.fillStyle = color;
            ctx.fillRect(x0, h - barH, bw, barH);

            if (t.bent) {
                ctx.fillStyle = cBent;
                ctx.fillRect(x0, 0, bw, Math.max(1, h * 0.12));
            }

            if (t.edit === 'deleted') {
                ctx.strokeStyle = cDelStroke;
                ctx.lineWidth = Math.max(1, bw * 0.8);
                ctx.beginPath();
                ctx.moveTo(x0, h * 0.15);
                ctx.lineTo(x0 + bw, h * 0.85);
                ctx.stroke();
            }
        }

        const curX = this._toView((frames.current + 0.5) / n) * w;
        if (curX >= -2 && curX <= w + 2) {
            ctx.fillStyle = cCur;
            ctx.fillRect(Math.max(0, curX - 1), 0, 2, h);
        }
    },
    // Pas d'abonnement scrapTheme.onChange ici : dataGlitch.js (chargé avant
    // ce fichier) en installe déjà un qui appelle window.dataGlitch.render(),
    // et render() EST cette méthode une fois Object.assign appliqué — un
    // second abonnement ne ferait que redessiner deux fois à chaque bascule.
});

// Pas-à-pas au clavier (←/→) pendant une pause de lecture — hors du squelette
// partagé (dataGlitch.js) par choix : c'est une commande propre à la lecture
// vidéo, pas un geste générique de fenêtre/zoom. Écouteur top-level plutôt
// que dans dataGlitch.init() : le script s'exécute une seule fois au
// chargement, pas besoin d'attendre un dotnetRef pour ARMER l'écouteur (juste
// pour AGIR, vérifié dans _stepFrame lui-même).
document.addEventListener('keydown', e => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    const active = document.activeElement;
    // Laisse le navigateur gérer nativement les flèches sur un champ de
    // saisie (curseur de texte, incrément d'un <input type=range>, etc.) —
    // sans ce garde-fou, régler la Densité au clavier ferait aussi avancer
    // la lecture d'une frame à chaque pression.
    if (active && (active.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT', 'BUTTON'].includes(active.tagName))) return;
    if (!window.dataGlitch._pb || window.dataGlitch._pb.playing) return;
    e.preventDefault();
    window.dataGlitch._stepFrame(e.key === 'ArrowLeft' ? -1 : 1);
});

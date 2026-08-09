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

    // pas de lecture en continu en v1 (juste un aperçu image par frame) :
    // présent pour que la barre d'espace ne fasse simplement rien, plutôt
    // que d'échouer silencieusement dans le squelette partagé.
    toggle(_kind) { },

    swap() {
        const lanes = document.getElementById('dmLanes');
        if (lanes) lanes.classList.toggle('swapped');
    },

    reset() {
        for (const kind of Object.keys(this._imageUrls)) this._revokeImage(kind);
        this._playPos = 0;
        this._renderPlayheads(['timeline']);
    },

    seekFraction(frac) {
        if (!this._frameCount || !this._dotnet) return;
        const idx = Math.min(this._frameCount - 1, Math.max(0, Math.round(frac * this._frameCount - 0.5)));
        this._dotnet.invokeMethodAsync('OnFrameClicked', idx);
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

        for (let i = startIdx; i < endIdx; i++) {
            const t = ticks[i];
            const x0 = this._toView(i / n) * w;
            const x1 = this._toView((i + 1) / n) * w;
            if (x1 < 0 || x0 > w) continue;
            const bw = Math.max(1, x1 - x0);

            let color = 'rgba(168,161,153,0.55)'; // P-frame ordinaire
            let barH = h * 0.4;
            if (t.isKeyframe) { color = '#FAA727'; barH = h * 0.7; }
            // abaissé de 0.9 à 0.8 : laisse la place au repère "bent" en haut
            // de colonne sans que les deux se chevauchent.
            if (t.edit === 'duplicated') { color = '#FFC35C'; barH = h * 0.8; }
            if (t.edit === 'deleted') { color = 'rgba(200,70,70,0.9)'; barH = h * 0.3; }

            ctx.fillStyle = color;
            ctx.fillRect(x0, h - barH, bw, barH);

            if (t.bent) {
                ctx.fillStyle = 'rgba(180,120,255,0.9)';
                ctx.fillRect(x0, 0, bw, Math.max(1, h * 0.12));
            }

            if (t.edit === 'deleted') {
                ctx.strokeStyle = 'rgba(230,110,110,0.95)';
                ctx.lineWidth = Math.max(1, bw * 0.8);
                ctx.beginPath();
                ctx.moveTo(x0, h * 0.15);
                ctx.lineTo(x0 + bw, h * 0.85);
                ctx.stroke();
            }
        }

        const curX = this._toView((frames.current + 0.5) / n) * w;
        if (curX >= -2 && curX <= w + 2) {
            ctx.fillStyle = '#FFF6E8';
            ctx.fillRect(Math.max(0, curX - 1), 0, 2, h);
        }
    },
});

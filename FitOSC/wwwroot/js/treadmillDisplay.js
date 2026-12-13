// Project the path and history onto one canvas. The scenery only needs positions and
// dimensions, so there's no retained mesh, material or GPU buffer for each face.
window.TreadmillDisplay = (() => {
    const accent = '#00d4aa';
    const greens = ['#2d5a3d', '#234a30', '#1a3a25'];
    const foliage = [
        // height above ground, half width, peak height
        [0.72, 0.70, 0.90], [1.22, 0.55, 0.80], [1.62, 0.40, 0.70], [1.92, 0.25, 0.50]
    ];
    const scenery = [];
    // Draw each layer immediately, then reuse its projected vertices for the next tree.
    const treeBase = [{}, {}, {}, {}];
    const treeTip = {};
    let canvas, ctx, labels, events;
    let width, height, focal, cameraY, sinPitch, cosPitch;
    let frame, lastTime = 0;
    let walking = false, speed = 0, horizontal = 0, targetSpeed = 0, targetHorizontal = 0;
    let gridOffset = 0;
    let history = { columns: [], selected: -1, visible: false };
    let callbacks, pointer, bars = [], blend = 0;

    function initialize(id) {
        const container = document.getElementById(id);
        canvas = document.createElement('canvas');
        ctx = canvas.getContext('2d', { alpha: false });
        labels = document.createElement('div');
        labels.className = 'treadmill-display-history-labels';
        container.append(canvas, labels);
        createScenery();
        syncLabels();
        resize();

        events = new AbortController();
        const options = { signal: events.signal };
        window.addEventListener('resize', resize, options);
        document.addEventListener('visibilitychange', visibilityChanged, options);
        canvas.addEventListener('mousemove', e => {
            pointer = { offsetX: e.offsetX, offsetY: e.offsetY };
        }, options);
        canvas.addEventListener('mouseleave', () => pointer = null, options);
        canvas.addEventListener('click', e => {
            const index = hitTest(e);
            if (index >= 0) callbacks?.invokeMethodAsync('SelectSession', index);
        }, options);
        // Hovering anywhere over the display, including the header, holds the charted stat.
        container.parentElement.addEventListener('mouseenter', () => callbacks?.invokeMethodAsync('SetHovered', true), options);
        container.parentElement.addEventListener('mouseleave', () => callbacks?.invokeMethodAsync('SetHovered', false), options);
        visibilityChanged();
    }

    function resize() {
        width = canvas.clientWidth;
        height = canvas.clientHeight;
        const scale = Math.min(window.devicePixelRatio, 1.5);
        canvas.width = Math.round(width * scale);
        canvas.height = Math.round(height * scale);
        ctx.setTransform(scale, 0, 0, scale, 0, 0);
        focal = height / (2 * Math.tan(Math.PI / 6)); // 60° vertical field of view
    }

    function visibilityChanged() {
        cancelAnimationFrame(frame);
        lastTime = 0;
        if (!document.hidden) frame = requestAnimationFrame(draw);
    }

    // Camera at z=10, looking up from the path to the columns as history rises.
    function project(x, y, z, point = {}) {
        const dy = y - cameraY;
        const depth = (10 - z) * cosPitch - dy * sinPitch;
        const scale = focal / depth;
        point.x = width / 2 + x * scale;
        point.y = height / 2 - (dy * cosPitch + (10 - z) * sinPitch) * scale;
        return point;
    }

    function fog(depth) {
        const t = Math.max(0, Math.min(1, (depth - 5) / 25));
        return 1 - t * t * (3 - 2 * t);
    }

    function line(a, b) {
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
    }

    function polygon(points, color, opacity) {
        ctx.beginPath();
        ctx.moveTo(points[0].x, points[0].y);
        for (let i = 1; i < points.length; i++) ctx.lineTo(points[i].x, points[i].y);
        ctx.closePath();
        ctx.fillStyle = color;
        ctx.globalAlpha = opacity;
        ctx.fill();
    }

    function drawGrid() {
        const far = project(0, 0, -20);
        const fade = ctx.createLinearGradient(0, far.y, 0, project(0, 0, 5).y);
        fade.addColorStop(0, '#2c2c2c00');
        fade.addColorStop(0.35, '#2c2c2cda');
        fade.addColorStop(1, '#2c2c2c');
        ctx.strokeStyle = fade;
        ctx.globalAlpha = 0.3;
        ctx.beginPath();
        for (let x = -40; x <= 40; x += 2) line(project(x, 0, -20), project(x, 0, 9));
        for (let z = -20 + (walking ? gridOffset : 0); z < 9; z += 2) {
            line(project(-40, 0, z), project(40, 0, z));
        }
        ctx.stroke();
    }

    function createScenery() {
        for (const side of [-1, 1]) {
            for (let i = 0; i < 8; i++) {
                scenery.push({
                    mountain: true, x: side * (12 + Math.random() * 8), z: -15 - i * 12,
                    size: 0.8 + Math.random() * 0.6, height: 5 + Math.random() * 6, phase: i * 0.5
                });
            }
            for (let row = 0; row < 3; row++) {
                for (let i = 0; i < 20; i++) {
                    const angle = Math.random() * Math.PI * 2;
                    scenery.push({
                        row, x: side * (5 + row * 2.5 + Math.random() * 1.5),
                        z: -i * 2.5 - row * 1.2 + (Math.random() - 0.5) * 1.5,
                        size: 0.7 + Math.random() * 0.6, phase: i * 0.3,
                        sin: Math.sin(angle), cos: Math.cos(angle)
                    });
                }
            }
        }
        scenery.sort((a, b) => a.z - b.z);
    }

    function pyramid(base, tip, color, shade, opacity, edgeOpacity) {
        for (let i = 0; i < 4; i++) {
            ctx.beginPath();
            line(base[i], base[(i + 1) % 4]);
            ctx.lineTo(tip.x, tip.y);
            ctx.fillStyle = i === 0 ? color : shade;
            ctx.globalAlpha = opacity * (i === 0 ? 1 : i === 2 ? 0.6 : 0.8);
            ctx.fill();
        }
        ctx.strokeStyle = color;
        ctx.globalAlpha = edgeOpacity;
        ctx.beginPath();
        for (let i = 0; i < 4; i++) {
            line(base[i], tip);
            line(base[i], base[(i + 1) % 4]);
        }
        ctx.stroke();
    }

    function drawMountain(item, time, fade) {
        const { x, z, size, height: h } = item;
        const y = walking ? 0 : Math.sin(time * 0.3 + item.phase) * 0.1;
        function contour(t) {
            const w = 4 * size * (1 - t * 0.8);
            const d = w * 0.625;
            const level = y + h * t;
            return [project(x - w, level, z + d), project(x + w, level, z + d),
                    project(x + w, level, z - d), project(x - w, level, z - d)];
        }
        pyramid(contour(0), project(x, y + h, z), accent, '#006652', 0.25 * fade, 0.6 * fade);
        for (const t of [0.3, 0.6]) {
            const ring = contour(t);
            ctx.globalAlpha = (0.4 - t * 0.2) * fade;
            ctx.beginPath();
            for (let i = 0; i < 4; i++) line(ring[i], ring[(i + 1) % 4]);
            ctx.stroke();
        }
    }

    function drawTree(tree, time, fade) {
        const { x, z, row, size, cos, sin } = tree;
        const sway = walking ? 0 : Math.sin(time * 0.5 + tree.phase) * 0.015;
        const vertical = size * (1 - blend);
        ctx.strokeStyle = '#3d2817';
        ctx.globalAlpha = 0.6 * fade;
        ctx.beginPath();
        line(project(x, 0, z, treeBase[0]), project(x - sway * vertical * 1.2, vertical * 1.2, z, treeTip));
        ctx.stroke();
        const opacity = 0.5 - row * 0.1;
        for (const [bottom, halfWidth, h] of foliage) {
            const y = bottom * vertical;
            const w = halfWidth * size;
            for (let i = 0; i < 4; i++) {
                const u = i === 0 || i === 3 ? -w : w;
                const v = i < 2 ? w * 0.4 : -w * 0.4;
                project(x - sway * y + u * cos + v * sin, y, z - u * sin + v * cos, treeBase[i]);
            }
            const top = y + h * vertical;
            project(x - sway * top, top, z, treeTip);
            pyramid(treeBase, treeTip, greens[row], greens[Math.min(row + 1, 2)],
                fade * opacity, fade * (opacity + 0.2));
        }
    }

    function drawScenery(time, distance) {
        let wrapped = false;
        if (distance) {
            for (const item of scenery) {
                item.z += distance;
                if (item.z > (item.mountain ? 5 : 10)) {
                    item.z -= item.mountain ? 96 : 50;
                    wrapped = true;
                }
            }
        }
        if (wrapped) scenery.sort((a, b) => a.z - b.z);
        for (const item of scenery) {
            const depth = 10 - item.z;
            if (depth >= 30 || depth < 1) continue;
            const radius = (item.mountain ? 5 : 0.9) * item.size;
            if ((Math.abs(item.x) - radius) * focal > width / 2 * (depth + radius + 1)) continue;
            if (item.mountain) drawMountain(item, time, fog(depth));
            else if (blend < 0.98) drawTree(item, time, fog(depth));
        }
    }

    function drawDirection() {
        const angle = -horizontal * Math.PI / 2;
        const length = Math.max(0.5, 4 * speed);
        const start = project(0, 0.5, 7.7);
        const fan = [start];
        for (let i = 0; i <= 12; i++) {
            const turn = angle * i / 12;
            fan.push(project(length * Math.sin(turn), 0.5, 7.7 - length * Math.cos(turn)));
        }
        polygon(fan, '#e0e0e0', 0.25 + Math.abs(horizontal) * 0.25);

        // Project both ends of the indicator at their own depth so it narrows in the distance.
        const dx = 0.04 * Math.cos(angle), dz = 0.04 * Math.sin(angle);
        const x = length * Math.sin(angle), z = 7.7 - length * Math.cos(angle);
        polygon([project(-dx, 0.5, 7.7 - dz), project(dx, 0.5, 7.7 + dz),
                 project(x + dx, 0.5, z + dz), project(x - dx, 0.5, z - dz)], '#e0e0e0', 1);
    }

    function syncLabels() {
        if (bars.length !== history.columns.length) {
            labels.replaceChildren();
            bars = history.columns.map(() => {
                const value = document.createElement('div');
                value.className = 'value';
                const date = document.createElement('div');
                date.className = 'date';
                labels.append(value, date);
                return { value, date, height: 0 };
            });
        }
        bars.forEach((bar, i) => {
            const column = history.columns[i];
            bar.value.textContent = column.value;
            bar.date.textContent = column.date + '\n' + column.time;
        });
    }

    function hitTest(event) {
        if (!history.visible || !event) return -1;
        return bars.findIndex(bar => event.offsetX >= bar.left && event.offsetX < bar.right &&
            event.offsetY >= bar.top && event.offsetY <= bar.bottom);
    }

    function drawColumn(x, w, h, hot) {
        const corners = y => [project(x - w, y, 0.45), project(x + w, y, 0.45),
                              project(x + w, y, -0.45), project(x - w, y, -0.45)];
        const base = corners(0);
        const top = corners(h);
        const strength = hot ? 2.2 : 1;
        polygon(base, '#0a2a22', 0.1 * strength);
        for (let i = 0; i < 4; i++) {
            const next = (i + 1) % 4;
            polygon([base[i], base[next], top[next], top[i]], i === 0 ? accent : '#00866b',
                (i === 0 ? 0.22 : 0.16) * strength);
        }
        polygon(top, accent, 0.45 * strength);
        ctx.strokeStyle = accent;
        ctx.globalAlpha = hot ? 1 : 0.6;
        ctx.beginPath();
        for (let i = 0; i < 4; i++) {
            const next = (i + 1) % 4;
            line(base[i], top[i]);
            line(base[i], base[next]);
            line(top[i], top[next]);
        }
        ctx.stroke();
    }

    function placeLabel(element, point, hot) {
        element.style.left = point.x + 'px';
        element.style.top = point.y + 'px';
        element.classList.toggle('hot', hot);
    }

    function drawHistory(time, ease) {
        labels.style.opacity = blend;
        if (!bars.length) {
            canvas.style.cursor = '';
            return;
        }
        const spacing = Math.min(2.05, 9 * width / (focal * bars.length));
        bars.forEach((bar, i) => {
            const target = history.visible ? Math.max(0.05, history.columns[i].height) * 4.2 : 0;
            bar.height += (target - bar.height) * ease;
            if (Math.abs(target - bar.height) < 0.001) bar.height = target;
            bar.x = (i - (bars.length - 1) / 2) * spacing;
            // The whole slot is clickable, including a minimum height for short sessions.
            bar.left = project(bar.x - spacing / 2, 0, 0).x;
            bar.right = project(bar.x + spacing / 2, 0, 0).x;
            const hitHeight = Math.max(0.8, bar.height);
            bar.top = Math.min(project(bar.x, hitHeight, 0.45).y, project(bar.x, hitHeight, -0.45).y);
            bar.bottom = project(bar.x, 0, 0.65).y;
        });
        const hovered = hitTest(pointer);
        canvas.style.cursor = hovered >= 0 ? 'pointer' : '';
        bars.forEach((bar, i) => {
            const hot = i === hovered || i === history.selected;
            const x = bar.x;
            if (i === history.selected) {
                const w = spacing * 0.375;
                polygon([project(x - w, 0, 0.65), project(x + w, 0, 0.65),
                         project(x + w, 0, -0.65), project(x - w, 0, -0.65)],
                         accent, (0.18 + 0.12 * Math.sin(time * 2)) * blend);
            }
            drawColumn(x, spacing * 0.27, bar.height, hot);
            if (bar.lastHeight !== bar.height || bar.lastBlend !== blend || bar.hot !== hot || bar.lastWidth !== width || bar.lastFocal !== focal) {
                placeLabel(bar.value, project(x, bar.height + 0.2, 0), hot);
                placeLabel(bar.date, project(x, 0, 0.6), hot);
                bar.lastHeight = bar.height;
                bar.lastBlend = blend;
                bar.hot = hot;
                bar.lastWidth = width;
                bar.lastFocal = focal;
            }
        });
    }

    function draw(now) {
        frame = requestAnimationFrame(draw);
        const target = history.visible ? 1 : 0;
        // Allow for timestamp rounding when every other refresh is a 30 fps frame.
        if (lastTime && now - lastTime < 1000 / 30 - 0.5) return;
        const dt = lastTime ? Math.min(0.2, (now - lastTime) / 1000) : 1 / 60;
        lastTime = now;

        const smooth = 1 - Math.pow(0.85, dt * 60);
        speed += (targetSpeed - speed) * smooth;
        horizontal += (targetHorizontal - horizontal) * smooth;
        const distance = walking ? speed * 3 * dt : 0;
        gridOffset = (gridOffset + distance) % 2;

        const ease = 1 - Math.exp(-(history.visible ? 3 : 10) * dt);
        const changing = blend !== target;
        blend += (target - blend) * ease;
        if (Math.abs(target - blend) < 0.001) blend = target;
        cameraY = 3 - 0.4 * blend;
        const pitch = Math.atan((cameraY - 2.4 * blend) / 10);
        sinPitch = Math.sin(pitch);
        cosPitch = Math.cos(pitch);

        ctx.globalAlpha = 1;
        ctx.fillStyle = '#121212';
        ctx.fillRect(0, 0, width, height);
        drawGrid();
        drawScenery(now / 1000, distance);
        if (walking) drawDirection();
        if (changing || history.visible) drawHistory(now / 1000, ease);
    }

    function dispose() {
        cancelAnimationFrame(frame);
        events.abort();
        canvas.remove();
        labels.remove();
        canvas = ctx = labels = events = pointer = callbacks = null;
        scenery.length = bars.length = 0;
        blend = gridOffset = speed = horizontal = targetSpeed = targetHorizontal = 0;
        walking = false;
        history = { columns: [], selected: -1, visible: false };
    }

    return {
        initialize,
        dispose,
        setWalking(enabled, velocity, direction) {
            walking = enabled;
            targetSpeed = velocity;
            targetHorizontal = direction;
        },
        setHistoryCallbacks(value) { callbacks = value; },
        setHistory(columns, selected, visible) {
            history = { columns, selected, visible };
            if (labels) syncLabels();
        }
    };
})();

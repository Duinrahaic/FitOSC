window.TreadmillDisplay = {
    scene: null,
    camera: null,
    renderer: null,
    grid: null,
    forwardIndicator: null,
    shadowFan: null,
    fanSegments: 6,
    scenery: [],
    isWalkingModeEnabled: false,
    speed: 0,
    targetSpeed: 0,
    horizontal: 0,
    targetHorizontal: 0,
    prevHorizontal: null,
    gridOffset: 0,
    speedSmoothingFactor: 0.15,

    targetFPS: 30,
    idleFPS: 15,
    animationFrameId: null,
    lastFrameTime: 0,
    nextFrameTime: 0,

    // Distance from camera (higher = closer to viewer)
    visualizationDistance: 7.7,

    // Global speed multiplier for all movement (adjust this to scale overall speed)
    globalSpeedMultiplier: 3.0,

    // Tree configuration
    treeSpacing: 2.5,
    treeCount: 20,
    treeSideOffset: 5,
    treeRowCount: 3, // Multiple rows of trees for forest depth

    // Mountain configuration
    mountainSpacing: 12,
    mountainCount: 8,

    // Session history: a column per recent session, raised while the belt is idle.
    // SessionHistory.razor supplies the columns; the scene draws and animates them.
    history: { columns: [], selected: -1, visible: false, rotationVersion: 0 },
    historyCallbacks: null,
    historyBars: [],
    historyGlow: null,
    historyLabels: null,
    historyPointer: null,
    historyHovered: -1,
    historyBlend: 0, // 0 = path view, 1 = history view
    historyRaycaster: new THREE.Raycaster(),
    historyPoint: new THREE.Vector3(),
    historyHits: [],
    historyIntersections: [],
    historyDirty: false,
    pointerDirty: false,
    historyEvents: null,
    historyRoot: null,
    rotationInterval: 10000,
    rotationTimer: null,
    historyMaxHeight: 4.2,
    historyMaxSpacing: 2.05,
    // Easing rates per second: rise gently while idle, clear out fast when the belt starts
    historyRiseRate: 3,
    historySinkRate: 10,

    initialize: function(containerId) {
        const container = document.getElementById(containerId);
        if (!container) {
            console.error('Container not found:', containerId);
            return false;
        }

        // Get container dimensions
        const width = container.clientWidth;
        const height = container.clientHeight;

        // Create scene
        this.scene = new THREE.Scene();
        this.scene.background = new THREE.Color(0x121212); // Match app background

        // Create camera
        this.camera = new THREE.PerspectiveCamera(60, width / height, 0.1, 1000);
        this.camera.position.set(0, 3, 10);
        this.camera.lookAt(0, 0, 0);

        // Create renderer with power-saving options
        try {
            this.renderer = new THREE.WebGLRenderer({ antialias: true, powerPreference: 'low-power' });
        } catch (error) {
            console.error('WebGL unavailable for the treadmill display', error);
            this.scene = this.camera = null;
            return false;
        }
        this.renderer.setPixelRatio(this.pixelRatio());
        this.renderer.setSize(width, height);
        container.appendChild(this.renderer.domElement);

        // Create retrowave grid
        this.createGrid();

        // Create wireframe mountains in background
        this.createMountains();

        // Create trees on left and right
        this.createTrees();

        // Create forward direction indicator
        this.createForwardIndicator();

        this.events = new AbortController();
        this.createHistory(container);
        this.frameCallback = now => this.animate(now);
        const options = { signal: this.events.signal };
        this.renderer.domElement.addEventListener('webglcontextrestored', () => this.requestFrame(), options);
        window.addEventListener('resize', () => this.onWindowResize(container), options);
        document.addEventListener('visibilitychange', () => this.visibilityChanged(), options);
        this.visibilityChanged();
        return true;
    },

    createGrid: function() {
        const gridSize = 100;
        const gridDivisions = 50;
        const gridColor = 0x2c2c2c; // Border color from variables

        // Create grid
        const grid = new THREE.GridHelper(gridSize, gridDivisions, gridColor, gridColor);
        grid.material.opacity = 0.3;
        grid.material.transparent = true;
        grid.position.y = 0;
        grid.rotation.x = 0;
        this.grid = grid;
        this.scene.add(grid);

        // Add fog for depth (near, far) - reduce far distance to bring horizon closer
        this.scene.fog = new THREE.Fog(0x121212, 5, 30);
    },

    // Author a peak once in local space. RGBA vertex colors keep the original
    // face shading and wireframe opacity without a material per triangle.
    createSceneryBatch: function(layers, count, isTree) {
        const faces = [], faceColors = [], lines = [], lineColors = [];
        const add = (positions, colors, tint, opacity, ...points) => {
            const color = new THREE.Color(tint);
            for (const point of points) {
                positions.push(...point);
                colors.push(color.r, color.g, color.b, opacity);
            }
        };
        const edge = (tint, opacity, a, b) => add(lines, lineColors, tint, opacity, a, b);
        const corners = (w, d, y) => [[-w, y, d], [w, y, d], [w, y, -d], [-w, y, -d]];
        if (isTree) edge(0x3d2817, 0.6, [0, 0, 0], [0, 1.2, 0]);

        for (const { y, width, depth, height, front, side, back, opacity, outline } of layers) {
            const base = corners(width / 2, depth / 2, y);
            const tip = [0, y + height, 0];
            const tints = [front, side, back, side];
            const alpha = [opacity, opacity * 0.8, opacity * 0.6, opacity * 0.8];
            for (let i = 0; i < 4; i++) {
                const a = base[i], b = base[(i + 1) % 4];
                add(faces, faceColors, tints[i], alpha[i], a, b, tip);
                edge(front, outline, a, tip);
                edge(front, outline, a, b);
            }
            if (!isTree) {
                for (const t of [0.3, 0.6]) {
                    const scale = (1 - t * 0.8) / 2;
                    const ring = corners(width * scale, depth * scale, height * t);
                    for (let i = 0; i < 4; i++)
                        edge(front, 0.4 - t * 0.2, ring[i], ring[(i + 1) % 4]);
                }
            }
        }

        const geometry = (positions, colors) => new THREE.BufferGeometry()
            .setAttribute('position', new THREE.Float32BufferAttribute(positions, 3))
            .setAttribute('color', new THREE.Float32BufferAttribute(colors, 4));
        const mesh = new THREE.InstancedMesh(geometry(faces, faceColors),
            new THREE.MeshBasicMaterial({ vertexColors: true, transparent: true, side: THREE.DoubleSide }), count);
        mesh.instanceMatrix.setUsage(THREE.DynamicDrawUsage);
        // Instances wrap past the camera, so a cached batch bounding sphere would go stale.
        mesh.frustumCulled = false;
        mesh.renderOrder = -1;
        this.scene.add(mesh);

        // Each outline also supplies the transform of its matching solid instance.
        const wire = geometry(lines, lineColors);
        const material = new THREE.LineBasicMaterial({ vertexColors: true, transparent: true });
        const outlines = [];
        for (let i = 0; i < count; i++) {
            const outline = new THREE.LineSegments(wire, material);
            outline.matrixAutoUpdate = false;
            this.scene.add(outline);
            outlines.push(outline);
        }
        return { mesh, outlines, isTree };
    },

    createMountains: function() {
        const mountains = this.createSceneryBatch([{
            y: 0, width: 8, depth: 5, height: 1,
            front: 0x00d4aa, side: 0x00a080, back: 0x0a2a22, opacity: 0.25, outline: 0.6
        }], this.mountainCount * 2, false);
        mountains.outlines.forEach((peak, i) => {
            const scale = 0.8 + Math.random() * 0.6;
            peak.scale.set(scale, 5 + Math.random() * 6, scale);
            peak.position.set((i % 2 ? 1 : -1) * (12 + Math.random() * 8), 0,
                -Math.floor(i / 2) * this.mountainSpacing - 15);
            peak.userData.phase = i * 0.5;
        });
        this.scenery.push(mountains);
    },

    createTrees: function() {
        const greens = [0x2d5a3d, 0x234a30, 0x1a3a25];
        for (let row = 0; row < this.treeRowCount; row++) {
            const front = greens[Math.min(row, greens.length - 1)];
            const side = greens[Math.min(row + 1, greens.length - 1)];
            const opacity = 0.5 - row * 0.1;
            const layers = [
                { y: 0.72, width: 1.4, height: 0.9 },
                { y: 1.22, width: 1.1, height: 0.8 },
                { y: 1.62, width: 0.8, height: 0.7 },
                { y: 1.92, width: 0.5, height: 0.5 }
            ].map(layer => ({
                ...layer, depth: layer.width * 0.4, front, side, back: side, opacity, outline: opacity + 0.2
            }));

            const trees = this.createSceneryBatch(layers, this.treeCount * 2, true);
            for (let i = 0; i < this.treeCount; i++) {
                const z = -i * this.treeSpacing - row * 1.2 + (Math.random() - 0.5) * 1.5;
                for (let j = 0; j < 2; j++) {
                    const tree = trees.outlines[i * 2 + j];
                    tree.position.set((j ? 1 : -1) * (this.treeSideOffset + row * 2.5 + Math.random() * 1.5), 0, z);
                    tree.scale.setScalar(0.7 + Math.random() * 0.6);
                    tree.rotation.y = Math.random() * Math.PI * 2;
                    tree.userData.phase = (row * this.treeCount * 2 + i * 2 + j) * 0.3;
                }
            }
            this.scenery.push(trees);
        }
        // Transparent faces are drawn from the far end of each row toward the camera.
        for (const batch of this.scenery) batch.outlines.reverse();
    },

    updateScenery: function(time, distance) {
        for (const { mesh, outlines, isTree } of this.scenery) {
            const visible = !isTree || this.historyBlend < 0.98;
            if (!visible && !mesh.visible && !distance) continue;
            mesh.visible = visible;
            const end = isTree ? 10 : 5;
            const length = isTree ? this.treeCount * this.treeSpacing : this.mountainCount * this.mountainSpacing;
            let wrapped = false;
            for (const outline of outlines) {
                outline.position.z += distance;
                if (outline.position.z > end) {
                    outline.position.z -= length;
                    wrapped = true;
                }
            }
            if (wrapped) outlines.sort((a, b) => a.position.z - b.position.z);
            for (let i = 0; i < outlines.length; i++) {
                const outline = outlines[i];
                outline.visible = visible;
                if (!visible) continue;
                if (isTree) {
                    outline.scale.y = outline.scale.x * (1 - this.historyBlend);
                    outline.rotation.z = this.isWalkingModeEnabled ? 0 : Math.sin(time * 0.5 + outline.userData.phase) * 0.015;
                } else {
                    outline.position.y = this.isWalkingModeEnabled ? 0 : Math.sin(time * 0.3 + outline.userData.phase) * 0.1;
                }
                outline.updateMatrix();
                mesh.setMatrixAt(i, outline.matrix);
            }
            if (visible) mesh.instanceMatrix.needsUpdate = true;
        }
    },

    createForwardIndicator: function() {
        // All points of the old tube were collinear. Rotate and stretch one
        // unit tube instead of rebuilding its vertices on every speed change.
        const path = new THREE.LineCurve3(new THREE.Vector3(), new THREE.Vector3(0, 0, -1));
        this.forwardIndicator = new THREE.Mesh(
            new THREE.TubeGeometry(path, 1, 0.04, 8, false),
            new THREE.MeshBasicMaterial({ color: 0xe0e0e0 })
        );
        this.forwardIndicator.position.set(0, 0.5, this.visualizationDistance);
        this.forwardIndicator.visible = false;
        this.scene.add(this.forwardIndicator);

        const geometry = new THREE.BufferGeometry();
        const vertices = new THREE.Float32BufferAttribute(new Float32Array((this.fanSegments + 2) * 3), 3);
        geometry.setAttribute('position', vertices.setUsage(THREE.DynamicDrawUsage));
        const indices = [];
        for (let i = 1; i <= this.fanSegments; i++) indices.push(0, i, i + 1);
        geometry.setIndex(indices);
        this.shadowFan = new THREE.Mesh(geometry, new THREE.MeshBasicMaterial({
            color: 0xe0e0e0, transparent: true, side: THREE.DoubleSide
        }));
        this.shadowFan.position.copy(this.forwardIndicator.position);
        this.shadowFan.frustumCulled = false;
        this.shadowFan.visible = false;
        this.scene.add(this.shadowFan);
    },

    updateDirection: function() {
        const length = Math.max(0.5, 4 * this.speed);
        const angle = -this.horizontal * Math.PI / 2;
        this.forwardIndicator.rotation.y = -angle;
        this.forwardIndicator.scale.z = length;
        this.shadowFan.scale.set(length, 1, length);
        if (this.prevHorizontal === this.horizontal) return;

        const positions = this.shadowFan.geometry.attributes.position;
        for (let i = 0; i <= this.fanSegments; i++) {
            const a = angle * i / this.fanSegments;
            positions.setXYZ(i + 1, Math.sin(a), 0, -Math.cos(a));
        }
        positions.needsUpdate = true;
        this.shadowFan.material.opacity = 0.25 + Math.abs(this.horizontal) * 0.25;
        this.prevHorizontal = this.horizontal;
    },

    createHistory: function(container) {
        // Pulsing patch of ground under the selected session
        this.historyGlow = new THREE.Mesh(
            new THREE.PlaneGeometry(1, 1),
            new THREE.MeshBasicMaterial({
                color: 0x00d4aa,
                transparent: true,
                opacity: 0,
                side: THREE.DoubleSide,
                depthWrite: false
            })
        );
        this.historyGlow.rotation.x = -Math.PI / 2;
        this.historyGlow.visible = false;
        this.scene.add(this.historyGlow);

        // HTML labels stay sharp; reposition them only when the chart moves
        this.historyLabels = document.createElement('div');
        this.historyLabels.className = 'treadmill-display-history-labels';
        container.appendChild(this.historyLabels);

        const options = { signal: this.events.signal };
        const canvas = this.renderer.domElement;
        const trackPointer = event => {
            const rect = canvas.getBoundingClientRect();
            this.historyPointer ??= new THREE.Vector2();
            this.historyPointer.set(
                (event.clientX - rect.left) / rect.width * 2 - 1,
                -(event.clientY - rect.top) / rect.height * 2 + 1
            );
            this.pointerDirty = true;
        };
        canvas.addEventListener('mousemove', trackPointer, options);
        canvas.addEventListener('mouseleave', () => {
            this.historyPointer = null;
            this.pointerDirty = true;
        }, options);
        canvas.addEventListener('click', event => {
            if (!this.history.visible) return;
            trackPointer(event);
            this.updateHistoryHover();
            if (this.historyHovered >= 0)
                this.historyCallbacks?.invokeMethodAsync('SelectSession', this.historyHovered);
        }, options);

        this.buildHistoryColumns();
    },

    createHistoryColumn: function(index) {
        const group = new THREE.Group();

        // Unit box standing on the ground; scaled to its width and height each frame
        const geometry = new THREE.BoxGeometry(1, 1, 0.9);
        geometry.translate(0, 0.5, 0);

        // BoxGeometry has four separate vertices for each face. Keep the six
        // original tints and opacities in one color attribute and draw the box once.
        const colors = [];
        const face = (tint, opacity) => {
            const color = new THREE.Color(tint);
            for (let i = 0; i < 4; i++) colors.push(color.r, color.g, color.b, opacity);
        };
        face(0x00a080, 0.2);  // right
        face(0x00a080, 0.2);  // left
        face(0x00d4aa, 0.45); // top
        face(0x0a2a22, 0.1);  // bottom
        face(0x00d4aa, 0.22); // front
        face(0x0a2a22, 0.15); // back
        geometry.setAttribute('color', new THREE.Float32BufferAttribute(colors, 4));
        const fill = new THREE.MeshBasicMaterial({
            vertexColors: true, transparent: true, side: THREE.DoubleSide, depthWrite: false
        });
        group.add(new THREE.Mesh(geometry, fill));

        const edges = new THREE.LineSegments(
            new THREE.EdgesGeometry(geometry),
            new THREE.LineBasicMaterial({ color: 0x00d4aa, transparent: true, opacity: 0.6 })
        );
        group.add(edges);

        // Invisible target filling the column's slot, so short columns are still easy to hover
        const hitGeometry = new THREE.BoxGeometry(1.8, 1, 1.3);
        hitGeometry.translate(0, 0.5, 0);
        const hit = new THREE.Mesh(hitGeometry, new THREE.MeshBasicMaterial({ visible: false }));
        hit.userData.columnIndex = index;
        group.add(hit);

        group.visible = false;
        this.scene.add(group);

        const value = document.createElement('div');
        value.className = 'value';
        const date = document.createElement('div');
        date.className = 'date';
        this.historyLabels.append(value, date);

        return { group, hit, fill, edges, value, date, height: 0 };
    },

    buildHistoryColumns: function() {
        this.historyBars.forEach(bar => {
            this.scene.remove(bar.group);
            bar.group.traverse(object => {
                object.geometry?.dispose();
                object.material?.dispose();
            });
            bar.value.remove();
            bar.date.remove();
        });

        this.historyBars = this.history.columns.map((_, i) => this.createHistoryColumn(i));
        this.historyHits.length = 0;
        this.historyIntersections.length = 0;
        this.historyHovered = -1;
        this.syncHistoryLabels();
    },

    syncHistoryLabels: function() {
        this.historyBars.forEach((bar, i) => {
            const column = this.history.columns[i];
            bar.value.textContent = column.value;
            bar.date.textContent = `${column.date}\n${column.time}`;
        });
    },

    // columns: oldest first, each { height (0-1 of the tallest), value, date, time }
    setHistory: function(columns, selected, visible, rotationVersion) {
        const countChanged = columns.length !== this.history.columns.length;
        const resetRotation = visible !== this.history.visible || rotationVersion !== this.history.rotationVersion;
        this.history = { columns, selected, visible, rotationVersion };
        if (resetRotation) this.resetHistoryRotation();
        this.historyDirty = true;

        if (!this.renderer) return;
        this.requestFrame();
        if (countChanged) {
            this.buildHistoryColumns();
        } else {
            this.syncHistoryLabels();
        }
    },

    // The Razor row can outlive a failed WebGL initialization, so it owns the rotation clock.
    setHistoryCallbacks: function(callbacks, row) {
        this.historyEvents?.abort();
        this.historyCallbacks = callbacks ?? null;
        this.historyRoot = row?.parentElement ?? null;
        if (!callbacks) {
            clearInterval(this.rotationTimer);
            this.historyEvents = null;
            this.history = { columns: [], selected: -1, visible: false, rotationVersion: 0 };
            return;
        }

        this.historyEvents = new AbortController();
        const options = { signal: this.historyEvents.signal };
        const reset = () => this.resetHistoryRotation();
        this.historyRoot.addEventListener('mouseenter', reset, options);
        this.historyRoot.addEventListener('mouseleave', reset, options);
        document.addEventListener('visibilitychange', reset, options);
        reset();
    },

    resetHistoryRotation: function() {
        clearInterval(this.rotationTimer);
        if (!this.history.visible || !this.historyCallbacks || document.hidden || this.historyRoot.matches(':hover'))
            return;

        const version = this.history.rotationVersion;
        this.rotationTimer = setInterval(() => this.historyCallbacks.invokeMethodAsync('Rotate', version), this.rotationInterval);
    },

    updateHistoryHover: function() {
        this.pointerDirty = false;
        this.historyHovered = -1;
        if (this.history.visible && this.historyPointer) {
            this.historyRaycaster.setFromCamera(this.historyPointer, this.camera);
            this.historyIntersections.length = 0;
            this.historyRaycaster.intersectObjects(this.historyHits, false, this.historyIntersections);
            const hit = this.historyIntersections[0];
            if (hit) this.historyHovered = hit.object.userData.columnIndex;
        }
        this.renderer.domElement.style.cursor = this.historyHovered >= 0 ? 'pointer' : '';
        this.historyBars.forEach((bar, i) => {
            const hot = i === this.history.selected || i === this.historyHovered;
            if (bar.hot === hot) return;
            bar.hot = hot;
            bar.fill.opacity = hot ? 2.2 : 1;
            bar.edges.material.opacity = hot ? 1 : 0.6;
            bar.value.classList.toggle('hot', hot);
            bar.date.classList.toggle('hot', hot);
        });
    },

    updateHistory: function(now, deltaTime) {
        if (this.historyDirty) this.layoutHistory(deltaTime);
        if (this.pointerDirty && (this.history.visible || this.historyHovered >= 0)) this.updateHistoryHover();
        if (!this.history.visible && !this.historyBlend) return;
        this.historyGlow.material.opacity = (0.18 + 0.12 * Math.sin(now * 0.002)) * this.historyBlend;
    },

    layoutHistory: function(deltaTime) {
        this.historyDirty = false;
        this.pointerDirty = true;
        const rate = this.history.visible ? this.historyRiseRate : this.historySinkRate;
        const ease = 1 - Math.exp(-rate * deltaTime);
        const approach = (current, target) => {
            if (Math.abs(target - current) < 0.001) return target;
            this.historyDirty = true;
            return current + (target - current) * ease;
        };

        const blend = this.historyBlend = approach(this.historyBlend, this.history.visible ? 1 : 0);
        this.camera.position.set(0, 3 - 0.4 * blend, 10);
        this.camera.lookAt(0, 2.4 * blend, 0);
        this.camera.updateMatrixWorld();
        this.historyLabels.style.opacity = blend;

        // Fit the row to the width of the view at the columns' depth
        const count = this.historyBars.length;
        const halfWidth = Math.tan(THREE.MathUtils.degToRad(this.camera.fov / 2)) * this.camera.position.z * this.camera.aspect;
        const spacing = Math.min(this.historyMaxSpacing, halfWidth * 1.8 / Math.max(count, 1));

        const width = this.historyLabels.clientWidth;
        const height = this.historyLabels.clientHeight;
        const place = (element, point) => {
            element.style.left = `${(point.x + 1) / 2 * width}px`;
            element.style.top = `${(1 - point.y) / 2 * height}px`;
        };

        this.historyHits.length = 0;
        this.historyBars.forEach((bar, i) => {
            const columnHeight = this.history.visible ? Math.max(0.05, this.history.columns[i].height) * this.historyMaxHeight : 0;
            bar.height = approach(bar.height, columnHeight);

            const x = (i - (count - 1) / 2) * spacing;
            bar.group.position.set(x, 0, 0);
            bar.group.scale.set(spacing * 0.54, Math.max(bar.height, 0.001), 1);
            bar.group.visible = bar.height > 0.005;
            if (bar.group.visible) this.historyHits.push(bar.hit);
            bar.hit.scale.y = Math.max(1, 0.8 / Math.max(bar.height, 0.001));

            bar.group.updateMatrixWorld();
            place(bar.value, this.historyPoint.set(x, bar.height + 0.2, 0).project(this.camera));
            place(bar.date, this.historyPoint.set(x, 0, 0.6).project(this.camera));
        });

        const selected = this.historyBars[this.history.selected];
        if (selected) {
            this.historyGlow.position.set(selected.group.position.x, 0.01, 0);
            this.historyGlow.scale.set(spacing * 0.75, 1.3, 1);
        }
        this.historyGlow.visible = !!selected && blend > 0;
    },

    setWalking: function(enabled, speed, horizontal) {
        this.targetSpeed = speed;
        this.targetHorizontal = horizontal;
        if (enabled !== this.isWalkingModeEnabled) this.nextFrameTime = 0;
        this.isWalkingModeEnabled = enabled;
        this.forwardIndicator.visible = enabled;
        this.shadowFan.visible = enabled;
        this.requestFrame();
    },

    requestFrame: function() {
        if (!document.hidden && this.animationFrameId === null)
            this.animationFrameId = requestAnimationFrame(this.frameCallback);
    },

    visibilityChanged: function() {
        if (document.hidden) {
            cancelAnimationFrame(this.animationFrameId);
            this.animationFrameId = null;
        } else if (this.animationFrameId === null) {
            this.lastFrameTime = this.nextFrameTime = 0;
            this.requestFrame();
        }
    },

    animate: function(now) {
        this.animationFrameId = null;
        if (now + 0.5 < this.nextFrameTime) {
            this.requestFrame();
            return;
        }

        // Keep the frame deadline independent of the monitor refresh rate.
        const active = this.isWalkingModeEnabled || this.historyDirty;
        const interval = 1000 / (active ? this.targetFPS : this.idleFPS);
        if (now - this.nextFrameTime >= interval) this.nextFrameTime = now;
        this.nextFrameTime += interval;
        const deltaTime = this.lastFrameTime ? Math.min(0.2, (now - this.lastFrameTime) / 1000) : 0.016;
        this.lastFrameTime = now;

        const smooth = 1 - Math.pow(1 - this.speedSmoothingFactor, deltaTime * 60);
        this.speed += (this.targetSpeed - this.speed) * smooth;
        this.horizontal += (this.targetHorizontal - this.horizontal) * smooth;
        if (Math.abs(this.targetSpeed - this.speed) < 0.00001) this.speed = this.targetSpeed;
        if (Math.abs(this.targetHorizontal - this.horizontal) < 0.00001) this.horizontal = this.targetHorizontal;
        const distance = this.isWalkingModeEnabled ? this.speed * this.globalSpeedMultiplier * deltaTime : 0;
        this.gridOffset = (this.gridOffset + distance) % 2;
        this.grid.position.z = this.isWalkingModeEnabled ? this.gridOffset : 0;

        this.updateHistory(now, deltaTime);
        this.updateScenery(now * 0.001, distance);
        if (this.isWalkingModeEnabled) this.updateDirection();
        this.renderer.render(this.scene, this.camera);

        // A stopped belt in walking mode has no sway, pulse or movement.
        // Let the next input wake the scene once interpolation has settled.
        if (this.isWalkingModeEnabled && this.speed === 0 && this.horizontal === this.targetHorizontal
            && !this.historyDirty && !this.history.visible) {
            this.lastFrameTime = this.nextFrameTime = 0;
            return;
        }
        this.requestFrame();
    },

    pixelRatio: function() {
        // Keep the WebGL backing resolution sharp when the window scales above 100%, while capping GPU load.
        const scale = window.fitOscScale || 1;
        return Math.min(window.devicePixelRatio * scale, 2);
    },

    onWindowResize: function(container) {
        const width = container.clientWidth;
        const height = container.clientHeight;
        if (!width || !height) return;
        this.renderer.setPixelRatio(this.pixelRatio());
        this.camera.aspect = width / height;
        this.camera.updateProjectionMatrix();
        this.renderer.setSize(width, height);
        this.historyDirty = true;
        this.nextFrameTime = 0;
        this.requestFrame();
    },

    dispose: function() {
        this.setHistoryCallbacks();
        if (!this.renderer) return;
        this.events.abort();
        cancelAnimationFrame(this.animationFrameId);
        this.animationFrameId = null;

        // Shared wireframe resources must be released only once.
        const resources = new Set();
        this.scene.traverse(object => {
            if (object.isInstancedMesh) resources.add(object);
            if (object.geometry) resources.add(object.geometry);
            if (object.material) resources.add(object.material);
        });
        for (const resource of resources) resource.dispose();
        this.renderer.dispose();
        this.renderer.domElement.remove();
        this.historyLabels.remove();

        this.renderer = this.scene = this.camera = this.grid = null;
        this.forwardIndicator = this.shadowFan = null;
        this.scenery.length = 0;
        this.isWalkingModeEnabled = false;
        this.speed = this.targetSpeed = this.horizontal = this.targetHorizontal = this.gridOffset = 0;
        this.prevHorizontal = null;
        this.historyBars.length = this.historyHits.length = this.historyIntersections.length = 0;
        this.historyGlow = this.historyLabels = this.historyPointer = null;
        this.historyRaycaster.camera = null;
        this.historyBlend = 0;
        this.historyDirty = this.pointerDirty = false;
    }
};

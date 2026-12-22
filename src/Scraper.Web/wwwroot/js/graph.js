// Draws every .graph block of the page with Cytoscape.js, from the JSON the server embedded.
// Node color is the categorical slot of its type and its shape is the type too, so color is
// never the only cue; the edge table under the drawing holds the same data.
(() => {
    const types = {
        Course: { color: '#257de0', shape: 'ellipse' },
        Department: { color: '#f47230', shape: 'round-rectangle' },
        Institution: { color: '#00b894', shape: 'hexagon' },
        Topic: { color: '#f2a600', shape: 'diamond' },
        BreadthCategory: { color: '#ee7fac', shape: 'triangle' },
    };

    const text = s => { const span = document.createElement('span'); span.textContent = s; return span; };

    const short = (s, max) => s.length > max ? s.slice(0, max - 2) + '…' : s;
    // A course is labelled by its code (its key is "site:code"); the full name shows on hover.
    const labelOf = n => n.type === 'Course' ? n.key.slice(n.key.indexOf(':') + 1) : short(n.name, 28);

    function showEvidence(panel, edge, names) {
        panel.replaceChildren();
        const title = document.createElement('p');
        title.append(text(`${names[edge.from] ?? edge.from} `), Object.assign(document.createElement('strong'), { textContent: edge.type }), text(` ${names[edge.to] ?? edge.to}`));
        panel.append(title);
        const list = document.createElement('ul');
        for (const v of edge.evidence) {
            const item = document.createElement('li');
            const link = Object.assign(document.createElement('a'), { href: v.url, target: '_blank', rel: 'noopener noreferrer', textContent: v.url });
            item.append(link, text(` (${v.source})`));
            if (v.span) { item.append(Object.assign(document.createElement('blockquote'), { textContent: `“${v.span}”` })); }
            list.append(item);
        }
        panel.append(list);
    }

    for (const block of document.querySelectorAll('.graph')) {
        const data = JSON.parse(block.querySelector('.graph-data').textContent);
        const canvas = block.querySelector('.canvas');
        const panel = block.querySelector('.evidence');
        if (typeof cytoscape === 'undefined') {
            canvas.replaceChildren(text('The drawing needs Cytoscape.js, which did not run; the edges are listed in the table below.'));
            continue;
        }

        const names = Object.fromEntries(data.nodes.map(n => [n.key, n.name]));
        const edges = Object.fromEntries(data.edges.map(e => [String(e.id), e]));
        const cy = cytoscape({
            container: canvas,
            elements: [
                ...data.nodes.map(n => ({
                    data: { id: n.key, label: labelOf(n), name: short(n.name, 60), type: n.type, start: data.start.includes(n.key), stub: !n.crawled },
                })),
                ...data.edges.map(e => ({ data: { id: String(e.id), source: e.from, target: e.to, label: e.type } })),
            ],
            style: [
                {
                    selector: 'node',
                    style: {
                        'background-color': n => (types[n.data('type')] ?? types.Course).color,
                        shape: n => (types[n.data('type')] ?? types.Course).shape,
                        width: 24, height: 24, label: 'data(label)', color: '#1f2633', 'font-size': 15,
                        'text-valign': 'bottom', 'text-margin-y': 4, 'border-width': 2, 'border-color': '#ffffff',
                    },
                },
                { selector: 'node[?start]', style: { width: 36, height: 36, 'border-color': '#1f2633', 'font-weight': 'bold' } },
                { selector: 'node[?stub]', style: { 'border-style': 'dashed', 'border-color': '#5b6473' } },
                {
                    selector: 'edge',
                    style: {
                        width: 2, 'line-color': '#b8bec9', 'target-arrow-color': '#b8bec9', 'target-arrow-shape': 'triangle',
                        'curve-style': 'bezier', label: data.edges.length <= 12 ? 'data(label)' : '', 'font-size': 12, color: '#5b6473', 'text-rotation': 'autorotate',
                        'text-background-color': '#ffffff', 'text-background-opacity': 1, 'text-background-padding': 1,
                    },
                },
                { selector: 'edge:selected, edge.hover', style: { label: 'data(label)', 'line-color': '#1f2633', 'target-arrow-color': '#1f2633', width: 3, 'z-index': 10 } },
                {
                    selector: 'node.hover',
                    style: { label: 'data(name)', 'text-background-color': '#ffffff', 'text-background-opacity': 1, 'text-background-padding': 2, 'z-index': 20 },
                },
            ],
            layout: { name: 'preset' }, // replaced below, once the distances are known
            wheelSensitivity: 0.3,
        });

        // A small neighborhood is spread by force. A large one goes on rings: the start in the middle,
        // its direct neighbors around it, then the next step out.
        if (data.nodes.length <= 60) {
            cy.layout({ name: 'cose', animate: false, padding: 30, nodeDimensionsIncludeLabels: true, nodeRepulsion: () => 20000, idealEdgeLength: () => 90 }).run();
        } else {
            const steps = {};
            cy.elements().bfs({ roots: cy.nodes('[?start]'), visit: (node, edge, from, order, depth) => { steps[node.id()] = depth; } });
            cy.edges().style('opacity', 0.45);
            cy.layout({ name: 'concentric', animate: false, padding: 20, minNodeSpacing: 6, concentric: n => -(steps[n.id()] ?? 9), levelWidth: () => 1 }).run();
        }

        cy.on('mouseover', 'node, edge', evt => evt.target.addClass('hover'));
        cy.on('mouseout', 'node, edge', evt => evt.target.removeClass('hover'));
        cy.on('tap', 'edge', evt => showEvidence(panel, edges[evt.target.id()], names));
        cy.on('tap', 'node', evt => {
            const key = evt.target.id();
            if (!data.start.includes(key)) {
                const params = new URLSearchParams({ node: key, depth: data.depth ?? 1 });
                if (data.types) { params.set('types', data.types); }
                window.location.href = '/graph?' + params.toString();
            }
        });
    }
})();

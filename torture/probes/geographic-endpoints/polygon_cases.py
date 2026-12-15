"""Geographic validity fixtures, contacts, and deterministic global polygons."""

import random
from itertools import product


def ring(points, precision=8):
    closed = points + points[:1]
    return (
        "("
        + ",".join(f"{lat:.{precision}f} {lon:.{precision}f}" for lat, lon in closed)
        + ")"
    )


def polygon(rings):
    return "POLYGON(" + ",".join(ring(points) for points in rings) + ")"


def multi(polygons, precision=8):
    return (
        "MULTIPOLYGON("
        + ",".join(
            "(" + ",".join(ring(points, precision) for points in rings) + ")"
            for rings in polygons
        )
        + ")"
    )


def square(low, high):
    return [(low, low), (low, high), (high, high), (high, low)]


def boundary_only_rings():
    return square(0, 10), [(0, 5), (5, 10), (5, 0)]


def recorded_components():
    yield (
        "recorded_global_components_1",
        [
            [
                (55.095784, 43.215101),
                (-1.549061, -106.976186),
                (25.691447, 176.152400),
                (-77.605773, 8.784222),
            ],
            [(21.909158, 172.938139), (28.962876, 174.095155), (26.699045, 174.007825)],
        ],
    )
    yield (
        "recorded_global_components_2",
        [
            [
                (-63.962352, -175.602231),
                (47.774240, -160.567110),
                (-32.437052, 70.954473),
                (10.638088, -84.992182),
            ],
            [(12.728225, -85.708396), (9.138578, -86.807402), (11.084715, -87.604848)],
        ],
    )


def overlay_pairs():
    first = polygon([[(-0.50, 1.23), (-0.40, 4.23), (2.50, 3.63)]])
    for i, middle in enumerate([(2.10, 4.33), (-0.65, 5.23)]):
        second = polygon([[(0.80, 2.63), middle, (1.70, 2.53)]])
        yield f"overlay_{i}_forward", first, second
        yield f"overlay_{i}_reverse", second, first


def rounded_components():
    def orientations(name, first, second, precision=10):
        for reverse, swap in product([False, True], repeat=2):
            rings = (second, first) if swap else (first, second)
            polygons = [[ring[::-1] if reverse else ring] for ring in rings]
            yield (
                f"{name}_{int(reverse)}{int(swap)}",
                multi(polygons, precision=precision),
            )

    # At ten decimal places these tips remain distinct in WKT even when
    # the inverse geodesic calculation returns zero distance.
    offsets = [-1e-10, 0.0, 1e-10]
    for i, tip in enumerate(product(offsets, repeat=2)):
        north = [tip, (2, 1), (2, -1)]
        for width, depth in [(1, 2), (1, 1), (2, 1), (1.5, 2)]:
            south = [(0, 0), (-depth, -width), (-depth, width)]
            yield from orientations(f"rounded_{i}_{width}_{depth}", north, south)

    east = [(0, 0), (-1, 1), (1, 1)]
    for i, tip in enumerate([(-1e-10, 0), (0, 1e-10), (0, 1e-6)]):
        west = [(0, 0), (2, -1), (0, -3), (-2, -1), tip]
        yield from orientations(f"shared_corner_{i}", west, east)

    # Both edges approach the tips from below. At one angular epsilon
    # the initial bearings can straddle even when the tips compare equal.
    left = [(2, -1), (0, 0), (-1, 2)]
    for i, longitude in enumerate([-1e-14, 0, 1e-14, 2e-14]):
        right = [(-2, -1), (0, longitude), (1, -2)]
        yield from orientations(f"upper_tips_{i}", left, right, precision=14)

    # The two southern vertices of the northern triangle give a zero
    # inverse distance. The bearings of its long edges still matter.
    for depth, longitude in [(1, -1), (1, 0), (1, 1), (2, -1)]:
        south = [(0, 0), (-depth, -1), (-depth, 1)]
        north = [(0, 1e-9), (0, 1e-8), (1, longitude)]
        yield from orientations(f"short_edge_{depth}_{longitude}", south, north)

    south = [(0, 0), (-1, -1), (-1, 1)]
    north = [(0, -1e-9), (-1e-8, 1e-8), (1, -2)]
    yield from orientations("short_edge_touch", south, north)

    # The adjacent vertices of the second component compare equal by
    # angle even though the inverse distance rounds up.
    first = [(13, 150), (12, 150), (14, 149), (13.83672941096512, 150.55398728698339)]
    second = [
        (15, 149),
        (13, 153),
        (13.836729410965127, 150.5539872869834),
        (13.836729410965129, 150.55398728698339),
    ]
    yield from orientations("equal_neighbors", first, second, precision=17)

    for name, vertices in [
        ("collapsed_triangle", [(0, 0), (0, 1e-14), (1, 1)]),
        ("collapsed_quad", [(0, 0), (0, 1e-14), (1, 1), (1, -1)]),
    ]:
        for reverse in [False, True]:
            points = vertices[::-1] if reverse else vertices
            yield (
                f"{name}_{int(reverse)}",
                "POLYGON(" + ring(points, precision=14) + ")",
            )


def cases(seed=9176):
    shell = square(0, 10)
    hole = square(2, 4)
    local = [
        ("hole_inside", [shell, hole]),
        ("hole_outside", [shell, square(12, 14)]),
        ("hole_shell_vertex", [shell, [(0, 0), (1, 2), (2, 1)]]),
        ("hole_shell_edge_point", [shell, [(0, 5), (2, 6), (2, 4)]]),
        ("hole_shell_edge_overlap", [shell, [(0, 2), (0, 4), (2, 4), (2, 2)]]),
        ("hole_crosses_shell", [shell, [(-1, 2), (-1, 4), (2, 4), (2, 2)]]),
        ("two_shell_contacts", [shell, [(5, 0), (8, 5), (5, 10), (2, 5)]]),
        ("holes_point_contact", [shell, hole, square(4, 6)]),
        ("holes_shared_edge", [shell, hole, [(4, 2), (4, 4), (6, 4), (6, 2)]]),
        ("holes_nested", [shell, square(2, 6), square(3, 4)]),
        ("duplicate_holes", [shell, hole, hole]),
        ("contact_cycle", [shell, [(2, 0), (5, 2), (2, 4)], [(8, 0), (8, 4), (5, 2)]]),
        (
            "common_contact",
            [
                shell,
                [(5, 5), (7, 4), (7, 6)],
                [(5, 5), (4, 7), (3, 6)],
                [(5, 5), (3, 3), (5, 3)],
            ],
        ),
    ]
    regions = [
        ("local", lambda lat, lon: (lat, lon)),
        ("antimeridian", lambda lat, lon: (lat, lon + 175 if lon <= 5 else lon - 185)),
        ("north", lambda lat, lon: (lat + 75, lon)),
        ("south", lambda lat, lon: (lat - 75, lon)),
    ]
    for region, transform in regions:
        for name, rings in local:
            for orientation in product([False, True], repeat=len(rings)):
                oriented = [
                    [
                        transform(lat, lon)
                        for lat, lon in (points[::-1] if reverse else points)
                    ]
                    for points, reverse in zip(rings, orientation, strict=True)
                ]
                suffix = "".join("1" if reverse else "0" for reverse in orientation)
                yield f"{region}_{name}_orientation_{suffix}", polygon(oriented)
    multipart = [
        ("components_disjoint", [[hole], [square(6, 8)]]),
        ("components_point_contact", [[hole], [square(4, 6)]]),
        ("components_edge_overlap", [[hole], [[(4, 2), (4, 4), (6, 4), (6, 2)]]]),
        ("components_overlap", [[hole], [square(3, 5)]]),
        ("component_inside_hole", [[shell, square(2, 8)], [square(3, 4)]]),
        ("component_inside_fill", [[shell], [square(3, 4)]]),
        ("components_identical", [[hole], [hole]]),
    ]
    for name, polygons in multipart:
        yield name, multi(polygons)
        yield name + "_swapped", multi(polygons[::-1])
    yield from rounded_components()
    enclosing, inscribed = boundary_only_rings()
    yield "hole_all_vertices_on_shell", polygon([enclosing, inscribed])
    yield "component_all_vertices_on_shell", multi([[enclosing], [inscribed]])
    yield (
        "components_two_point_contacts",
        multi(
            [
                [[(0, 0), (0, 10), (10, 5)]],
                [[(0, 0), (-1, 4), (0, 10), (-3, 10), (-3, 0)]],
            ]
        ),
    )
    yield (
        "components_common_contact",
        multi(
            [
                [[(5, 5), (7, 4), (7, 6)]],
                [[(5, 5), (4, 7), (3, 6)]],
                [[(5, 5), (3, 3), (5, 3)]],
            ]
        ),
    )
    yield (
        "hole_crosses_at_vertices",
        polygon(
            [
                shell,
                [(1, 0), (2, 2), (3, 0), (2, -2)],
            ]
        ),
    )
    for name, components in recorded_components():
        yield name, multi([[points] for points in components])
    yield (
        "collection_valid_hole",
        "GEOMETRYCOLLECTION(POINT(0 0)," + polygon([shell, hole]) + ")",
    )
    yield (
        "collection_invalid_hole",
        "GEOMETRYCOLLECTION(POINT(0 0)," + polygon([shell, square(12, 14)]) + ")",
    )
    for reverse in [False, True]:
        cap = [(80, -120), (80, 0), (80, 120)]
        polar_hole = [(85, -120), (85, 0), (85, 120)]
        island = [(87, -120), (87, 0), (87, 120)]
        hexagon = [(85, 180), (85, -120), (85, -60), (85, 0), (85, 60), (85, 120)]
        south_island = [(84, -1), (84.01, -1), (84, -0.99)]
        if reverse:
            cap, polar_hole, island = cap[::-1], polar_hole[::-1], island[::-1]
            hexagon, south_island = hexagon[::-1], south_island[::-1]
        yield f"polar_hole_{reverse}", polygon([cap, polar_hole])
        yield f"polar_island_{reverse}", multi([[cap, polar_hole], [island]])
        yield f"polar_nested_fill_{reverse}", multi([[cap], [polar_hole]])
        yield f"polar_boundary_island_{reverse}", multi([[cap, hexagon], [polar_hole]])
        yield (
            f"polar_south_island_{reverse}",
            multi([[cap, polar_hole], [south_island]]),
        )
    rng = random.Random(seed)
    for case in range(300):
        shell = [(rng.uniform(-80, 80), rng.uniform(-179, 179)) for _ in range(4)]
        latitude, longitude = rng.uniform(-79, 79), rng.uniform(-178, 178)
        triangle = [
            (latitude, longitude),
            (latitude + 0.01, longitude),
            (latitude, longitude + 0.01),
        ]
        yield f"global_hole_{case}", polygon([shell, triangle])
        yield f"global_components_{case}", multi([[shell], [triangle]])
    for case in range(100):
        first, second = [
            [(rng.uniform(-80, 80), rng.uniform(-179, 179)) for _ in range(4)]
            for _ in range(2)
        ]
        yield f"global_ring_hole_{case}", polygon([first, second])
        yield f"global_ring_components_{case}", multi([[first], [second]])

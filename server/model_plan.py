"""Validate declarative CAD input before sending it to the UI thread."""
from __future__ import annotations

import json
from pathlib import Path
import re
from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, FiniteFloat, StringConstraints, TypeAdapter, model_validator

from pipe_client import BridgeError


ROOT = Path(__file__).resolve().parents[1]
DEMO_INPUT = ROOT / "macros" / "pcb-assembly" / "example.json"
Name = Annotated[str, StringConstraints(strip_whitespace=True, min_length=1)]
Id = Annotated[str, StringConstraints(pattern=r"^[A-Za-z][A-Za-z0-9_-]{0,62}$")]
Positive = Annotated[FiniteFloat, Field(gt=0)]
Point2 = tuple[FiniteFloat, FiniteFloat]
Point3 = tuple[FiniteFloat, FiniteFloat, FiniteFloat]
Edge = Point2 | tuple[FiniteFloat, FiniteFloat, FiniteFloat, FiniteFloat]


class Parameters(BaseModel):
    model_config = ConfigDict(extra="forbid")


class Profile(Parameters):
    z: Point2
    circle: tuple[FiniteFloat, FiniteFloat, Positive] | None = None
    start: Point2 | None = None
    edges: Annotated[list[Edge], Field(min_length=2)] | None = None

    @model_validator(mode="after")
    def check_geometry(self):
        if self.z[1] <= self.z[0]:
            raise ValueError("the upper Z must be above the lower Z")
        if self.circle is not None:
            if self.start is not None or self.edges is not None:
                raise ValueError("choose a circle or a closed contour")
        else:
            if self.start is None or self.edges is None or self.edges[-1][:2] != self.start:
                raise ValueError("provide a circle or a closed contour with start and edges")
            previous = self.start
            area = 0.0
            has_arc = False
            for edge in self.edges:
                end = edge[:2]
                if end == previous:
                    raise ValueError("an edge has identical ends")
                if len(edge) == 4:
                    has_arc = True
                    cross = (end[0] - previous[0]) * (edge[3] - previous[1]) - (
                        end[1] - previous[1]) * (edge[2] - previous[0])
                    if cross == 0:
                        raise ValueError("the arc requires three non-collinear points")
                area += (previous[0] - self.start[0]) * (end[1] - self.start[1]) - (
                    previous[1] - self.start[1]) * (end[0] - self.start[0])
                previous = end
            if not has_arc and area == 0:
                raise ValueError("a polygon profile must enclose a non-zero area")
        return self


class Feature(Profile):
    name: Name
    op: Literal["add", "cut"]
    body: Name | None = None
    color: Annotated[str, StringConstraints(pattern=r"^#[0-9A-Fa-f]{6}$")] | None = None
    axis: Literal["X", "Y", "Z"] = "Z"


class Marking(Parameters):
    value: Name
    at: Point3
    size: Positive
    relief: Positive
    angle: FiniteFloat = 0


class ModelFile(Parameters):
    id: Id
    name: Name

    @model_validator(mode="after")
    def check_filename(self):
        if re.fullmatch(r"CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]", self.id, re.I):
            raise ValueError("the ID is a reserved Windows filename")
        return self


class Part(ModelFile):
    kind: Literal["pcb", "component", "resistor", "case", "mount"]
    source: Name
    revision: Name | None = None
    scale: Positive
    features: Annotated[list[Feature], Field(min_length=1)]
    marking: Marking | None = None
    artwork: list[Marking] | None = None
    color: Annotated[str, StringConstraints(pattern=r"^#[0-9A-Fa-f]{6}$")] | None = None
    material: Name | None = None
    drawing_note: Name | None = None

    @model_validator(mode="after")
    def check_part(self):
        if self.features[0].op != "add":
            raise ValueError("the first feature must add material")
        if self.kind == "pcb" and not self.revision:
            raise ValueError("PCB revision is required")
        if self.kind == "resistor" and self.marking is None:
            raise ValueError("resistor marking is required")
        if any(f.body for f in self.features):
            initialized = set()
            for feature in self.features:
                if not feature.body:
                    raise ValueError("name every body in a multi-body part")
                if feature.op == "cut" and feature.body not in initialized:
                    raise ValueError(f"cutting requires a previous operation on {feature.body}")
                initialized.add(feature.body)
        return self


class Placement(Parameters):
    part: Id
    name: Name
    at: Point3
    angle: FiniteFloat
    bottom: bool


class Assembly(ModelFile):
    scale: Positive
    instances: Annotated[list[Placement], Field(min_length=1)]
    clearances: list[tuple[Name, Name]] = Field(default_factory=list)
    pcb_only: bool = False
    drawing_note: Name | None = None

    @model_validator(mode="after")
    def check_pairs(self):
        names = {item.name.casefold() for item in self.instances}
        if len(names) != len(self.instances):
            raise ValueError("instance names must be unique")
        for first, second in self.clearances:
            a, b = first.casefold(), second.casefold()
            if a == b or a not in names or b not in names:
                raise ValueError(f"clearance requires two existing, distinct instances: {first}, {second}")
        return self


class Course(Parameters):
    author: Annotated[str, StringConstraints(max_length=45)]
    group: Annotated[str, StringConstraints(max_length=20)]
    designation: Annotated[str, StringConstraints(max_length=35)] = ""


class HistoryPrototypes(Parameters):
    model: Name
    drawing: Name

    @model_validator(mode="after")
    def check_paths(self):
        for value in (self.model, self.drawing):
            path = Path(value)
            if not path.is_absolute() or path.suffix.casefold() != ".grs" or not path.is_file():
                raise ValueError(f"Expected an existing absolute GRS prototype path: {value}")
        return self


class Project(Parameters):
    student: str = ""
    variant: Name
    parts: Annotated[list[Part], Field(min_length=1)]
    assemblies: Annotated[list[Assembly], Field(min_length=1)]
    course: Course | None = None
    history: HistoryPrototypes | None = None

    @model_validator(mode="after")
    def check_references(self):
        ids = {item.id.casefold() for item in [*self.parts, *self.assemblies]}
        if len(ids) != len(self.parts) + len(self.assemblies):
            raise ValueError("part and assembly file IDs must be unique")
        parts = {item.id: item.kind for item in self.parts}
        used = set()
        errors = []
        for assembly in self.assemblies:
            refs = {item.part for item in assembly.instances}
            used.update(refs)
            if unknown := refs - parts.keys():
                errors.append(f"{assembly.id}: unknown parts {', '.join(sorted(unknown))}")
            kinds = {parts[ref] for ref in refs & parts.keys()}
            if not {"pcb", "case"} <= kinds and not (self.course and assembly.pcb_only and "pcb" in kinds):
                errors.append(f"{assembly.id}: PCB and case are required")
        if self.course and sum(not assembly.pcb_only for assembly in self.assemblies) != 1:
            errors.append("the course package needs exactly one main assembly")
        if unused := parts.keys() - used:
            errors.append(f"parts without instances: {', '.join(sorted(unused))}")
        if errors:
            raise ValueError("; ".join(errors))
        return self


class PcbPlan(Parameters):
    kind: Literal["pcb"]
    units: Literal["mm"]
    project: Project


class ProfileOperation(Profile):
    id: Id
    kind: Literal["extrude_add", "extrude_cut"]
    base: Id | None = None


class ProfilePartPlan(ModelFile):
    kind: Literal["profile_part"]
    units: Literal["mm"]
    source: Name
    operations: Annotated[list[ProfileOperation], Field(min_length=1, max_length=200)]

    @model_validator(mode="after")
    def check_operation_order(self):
        previous = None
        seen = set()
        for operation in self.operations:
            if operation.id in seen or operation.base != previous:
                raise ValueError(f"{operation.id}: provide a unique ID and reference the previous body")
            if previous is None and operation.kind != "extrude_add":
                raise ValueError("the first operation must add material")
            seen.add(operation.id)
            previous = operation.id
        return self


PLAN = TypeAdapter(Annotated[PcbPlan | ProfilePartPlan, Field(discriminator="kind")])


def demo_plan() -> dict:
    project = json.loads(DEMO_INPUT.read_text(encoding="utf-8-sig"))
    if project["variant"] != "DEMO":
        raise BridgeError("invalid_demo", "The bundled project must be labeled DEMO.")
    return {"kind": "pcb", "units": "mm", "project": project}
